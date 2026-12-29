using System.Text;
using Xunit;

namespace RedactingPty.Tests;

/// <summary>
/// The span methods (issue #22): the same output as 1.3.0's strings (<see cref="StringStreamRedactor"/>, frozen) for
/// every split, no allocation per chunk, and no unredacted text left in a buffer.
/// </summary>
public class StreamRedactorSpanTests
{
    /// <summary>Finds every occurrence of its words, holding only what can still become one; allocates nothing itself.</summary>
    private sealed class WordMatcher(params string[] words) : IStreamMatcher
    {
        public bool Throws { get; set; }

        public int MaxMatchLength => words.Max(w => w.Length);

        public void FindMatches(ReadOnlySpan<char> window, ICollection<StreamMatch> matches)
        {
            if (Throws)
                throw new InvalidOperationException("matcher");
            foreach (var word in words)
                for (var at = 0; at + word.Length <= window.Length; at++)
                    if (window.Slice(at, word.Length).SequenceEqual(word))
                        matches.Add(new StreamMatch(at, word.Length, "<m>"));
        }

        public int PendingFrom(ReadOnlySpan<char> window)
        {
            var from = window.Length;
            foreach (var word in words)
                for (var held = 1; held < word.Length && held <= window.Length; held++)
                    if (window[^held..].SequenceEqual(word.AsSpan(0, held)))
                        from = Math.Min(from, window.Length - held);
            return from;
        }
    }

    // A small alphabet, so finds overlap, chain and straddle; surrogates, paired and alone; a label's own characters.
    private static readonly string[] Pieces = ["a", "b", "ab", "ba", "c", "\r\n", "[", "]", "\ud83d\ude00", "\ud83d", "\ude00", "é"];

    private static string Text(Random random, int pieces) =>
        string.Concat(Enumerable.Range(0, pieces).Select(_ => Pieces[random.Next(Pieces.Length)]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EverySplit_GivesWhatTheStringsGave(bool withMatchers)
    {
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            // Replacements hold finds' characters: on the path without matchers a later find also meets an earlier label.
            var replacements = Enumerable.Range(0, random.Next(4))
                .Select(_ => new StreamReplacement(Text(random, random.Next(5)), Text(random, random.Next(4)))).ToList();
            IStreamMatcher[] matchers = withMatchers
                ? [new WordMatcher(Text(random, random.Next(1, 5)), "ab"), new WordMatcher(Text(random, random.Next(1, 7)))] : [];
            var old = new StringStreamRedactor(replacements, matchers);
            var strings = new StreamRedactor(replacements, matchers);
            var spans = new StreamRedactor(replacements, matchers);
            var output = new ZeroedBuffer<char>();

            for (var step = 0; step < 30; step++)
            {
                output.Clear();
                string expected, actual;
                if (random.Next(8) == 0)
                {
                    (expected, actual) = (old.Release(), strings.Release());
                    spans.Release(output);
                }
                else
                {
                    var chunk = Text(random, random.Next(random.Next(2) == 0 ? 3 : 40));
                    (expected, actual) = (old.ProcessChunk(chunk), strings.ProcessChunk(chunk));
                    spans.ProcessChunk(chunk, output);
                }
                Assert.Equal($"seed {seed}, step {step}: {expected}", $"seed {seed}, step {step}: {actual}");
                Assert.Equal($"seed {seed}, step {step}: {expected}", $"seed {seed}, step {step}: {output.Written}");
                Assert.True(old.HasHeld == spans.HasHeld && old.HasHeld == strings.HasHeld, $"seed {seed}, step {step}: held");
            }
            output.Clear();
            var rest = old.Flush();
            spans.Flush(output);
            Assert.True(rest == strings.Flush() && output.Written.SequenceEqual(rest), $"seed {seed}: the end");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ACleanChunk_AllocatesNothing(bool withMatchers, bool withATail)
    {
        // The held tail: the start of a find (with matchers), or the longest find's length less one (without).
        var replacements = withATail || withMatchers ? new[] { new StreamReplacement("hunter2", "[pw]") } : [];
        var redactor = new StreamRedactor(replacements, withMatchers ? [new WordMatcher("swordfish", "xyzzy")] : []);
        var output = new ZeroedBuffer<char>();
        var chunk = new string('q', 4000) + (withATail ? "\nhunt" : "\n");
        var written = 0L;

        void Chunks(int count)
        {
            for (var k = 0; k < count; k++)
            {
                output.Clear();
                redactor.ProcessChunk(chunk, output);
                written += output.Length;
            }
        }

        Chunks(20);
        Assert.Equal(withATail, redactor.HasHeld);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Chunks(200);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(written > 200 * 4000);
    }

    /// <summary>A masked chunk needs no allocation either: labels are copied from the caller's strings.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMaskedChunk_AllocatesNothing(bool withMatchers)
    {
        var redactor = new StreamRedactor([new("hunter2", "[pw]"), new("other", "[o]")], withMatchers ? [new WordMatcher("swordfish")] : []);
        var output = new ZeroedBuffer<char>();
        const string Chunk = "a hunter2 b other c swordfish d hunter2\n";
        for (var k = 0; k < 20; k++)
            redactor.ProcessChunk(Chunk, output);
        Assert.DoesNotContain("hunter2", new string(output.Written));
        Assert.Contains("[pw] b [o]", new string(output.Written));
        output.Clear();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var k = 0; k < 20; k++)
            redactor.ProcessChunk(Chunk, output);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>A runner's whole way: bytes read, decoded, redacted, encoded.</summary>
    [Fact]
    public void ARunnersChunk_AllocatesNothing()
    {
        var pump = new RedactingPump(new UTF8Encoding(false), [new("hunter2", "[pw]")]);
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("clean é output hunter2\n", 100)));

        long Chunks(int count)
        {
            var written = 0L;
            for (var k = 0; k < count; k++)
            {
                bytes.CopyTo(pump.ReadBuffer, 0);
                written += pump.Process(bytes.Length).Length;
            }
            return written;
        }

        Chunks(20);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var written = Chunks(100);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(written > 0);
    }

    private static void AssertZero(StreamRedactor redactor) =>
        Assert.All(redactor.Buffers, b => Assert.Equal(-1, b.Everything.IndexOfAnyExcept('\0')));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterTheEnd_NothingIsLeftInTheBuffers(bool withMatchers)
    {
        var redactor = new StreamRedactor([new("hunter2", "[pw]"), new("[pw] x", "[y]")], withMatchers ? [new WordMatcher("swordfish")] : []);
        var output = new ZeroedBuffer<char>();
        foreach (var chunk in new[] { "one hunter2 x two hun", "ter2 swordf", "ish hunter", new string('z', 5000) + "hunt" })
        {
            redactor.ProcessChunk(chunk, output);
            // Between chunks only the tail is there.
            var tail = redactor.Buffers.First();
            Assert.Equal(-1, tail.Everything[tail.Length..].IndexOfAnyExcept('\0'));
            Assert.All(redactor.Buffers.Skip(1), b => Assert.Equal(-1, b.Everything.IndexOfAnyExcept('\0')));
        }
        Assert.True(redactor.HasHeld);
        redactor.Flush(output);

        Assert.False(redactor.HasHeld);
        AssertZero(redactor);
        redactor.ProcessChunk("hunter2 again");
        redactor.Flush();
        AssertZero(redactor);
    }

    /// <summary>A failing matcher: nothing written, the chunk dropped and zeroed, the tail as it was (as with strings).</summary>
    [Fact]
    public void AfterAFailure_TheChunkIsGone_AndTheTailStays()
    {
        var matcher = new WordMatcher("swordfish");
        var redactor = new StreamRedactor([], [matcher]);
        var strings = new StringStreamRedactor([], [matcher]);
        var output = new ZeroedBuffer<char>();
        redactor.ProcessChunk("x sword", output);
        Assert.Equal(strings.ProcessChunk("x sword"), new string(output.Written));
        output.Clear();

        matcher.Throws = true;
        Assert.Throws<InvalidOperationException>(() => redactor.ProcessChunk("SECRET", output));
        Assert.Throws<InvalidOperationException>(() => strings.ProcessChunk("SECRET"));
        Assert.Equal(0, output.Length);
        var window = redactor.Buffers.First();
        Assert.Equal("sword", new string(window.Written));
        Assert.Equal(-1, window.Everything[window.Length..].IndexOfAnyExcept('\0'));

        matcher.Throws = false;
        redactor.ProcessChunk("fish", output);
        Assert.Equal("<m>", new string(output.Written));
        Assert.Equal("<m>", strings.ProcessChunk("fish"));

        redactor.ProcessChunk("sword", output);
        matcher.Throws = true;
        Assert.Throws<InvalidOperationException>(() => redactor.Flush(output));
        AssertZero(redactor);
    }

    /// <summary>A runner's failure: one marker, nothing after it, and no buffer keeps what the child wrote.</summary>
    [Fact]
    public void ARunnersFailure_LeavesTheMarkerAlone()
    {
        var matcher = new WordMatcher("swordfish");
        var pump = new RedactingPump(Encoding.UTF8, MatcherCarrier.For([], new RedactionOptions { Matchers = [matcher] }));
        string Process(string text) => Encoding.UTF8.GetString(pump.Process(Encoding.UTF8.GetBytes(text, pump.ReadBuffer)));

        Assert.Equal("ok ", Process("ok sword"));
        Assert.True(pump.HasHeld);
        matcher.Throws = true;
        Assert.Equal(RedactionRelay.FailureMarker + Environment.NewLine, Process("SECRET"));
        Assert.All(pump.Buffers, b => Assert.Equal(-1, b.Everything.IndexOfAnyExcept('\0'))); // the held tail too, at once
        matcher.Throws = false;
        Assert.Equal("", Process("more"));
        Assert.True(pump.Release().IsEmpty);
        Assert.False(pump.HasHeld);
        Assert.Throws<InvalidOperationException>(pump.ThrowIfFailed);
        Assert.Equal(-1, pump.ReadBuffer.AsSpan().IndexOfAnyExcept((byte)0));
        Assert.Equal(-1, pump.Chars.IndexOfAnyExcept('\0'));
    }

    /// <summary>A decoder that throws has written what came before: nothing of it stays.</summary>
    [Fact]
    public void ADecodersFailure_LeavesNoText()
    {
        var pump = new RedactingPump(new UTF8Encoding(false, throwOnInvalidBytes: true), [new("hunter2", "[pw]")]);
        byte[] bytes = [.. "hunter2 and more"u8, 0xFF, 0xFE];
        bytes.CopyTo(pump.ReadBuffer, 0);
        Assert.Throws<DecoderFallbackException>(() => pump.Process(bytes.Length));
        Assert.Equal(-1, pump.ReadBuffer.AsSpan().IndexOfAnyExcept((byte)0));
        Assert.Equal(-1, pump.Chars.IndexOfAnyExcept('\0'));
    }

    /// <summary>A stream given up half-way, as when a runner stops waiting for the child's descendants.</summary>
    [Fact]
    public void Discard_LeavesNoText()
    {
        var pump = new RedactingPump(Encoding.UTF8, [new("hunter2-and-more", "[pw]")]);
        pump.Process(Encoding.UTF8.GetBytes("text hunter2-and", pump.ReadBuffer));
        Assert.True(pump.HasHeld);
        pump.Discard();
        Assert.False(pump.HasHeld);
        Assert.True(pump.Release().IsEmpty);
        Assert.All(pump.Buffers, b => Assert.Equal(-1, b.Everything.IndexOfAnyExcept('\0')));
        Assert.Equal(-1, pump.Chars.IndexOfAnyExcept('\0'));
    }

    private sealed class HoldsAll : IStreamMatcher
    {
        public int MaxMatchLength => 1;
        public void FindMatches(ReadOnlySpan<char> window, ICollection<StreamMatch> matches) { }
        public int PendingFrom(ReadOnlySpan<char> window) => 0;
    }

    /// <summary>The one case that goes on allocating: text held back without end. The buffer doubles, so it stays in proportion to the text.</summary>
    [Fact]
    public void AMatcherThatHoldsEverything_AllocatesInProportion()
    {
        var redactor = new StreamRedactor([], [new HoldsAll()]);
        var output = new ZeroedBuffer<char>();
        var chunk = new string('q', 4096);
        redactor.ProcessChunk(chunk, output);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var k = 0; k < 200; k++)
            redactor.ProcessChunk(chunk, output);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 1, 4L * 201 * chunk.Length * sizeof(char));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Growing_ZeroesTheOldArray()
    {
        var buffer = new ZeroedBuffer<char>();
        buffer.Append("secret");
        var old = buffer.Items;
        buffer.Append(new string('x', old.Length));

        Assert.NotSame(old, buffer.Items);
        Assert.StartsWith("secretxxx", new string(buffer.Written));
        Assert.Equal(-1, old.AsSpan().IndexOfAnyExcept('\0'));
        buffer.RemoveStart(6);
        Assert.Equal(old.Length, buffer.Length);
        Assert.Equal(-1, buffer.Everything[buffer.Length..].IndexOfAnyExcept('\0'));
    }
}
