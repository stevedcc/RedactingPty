using System.Runtime.ExceptionServices;
using System.Text;

namespace RedactingPty;

/// <summary>
/// One stream's way through a runner: bytes read from the child, decoded, redacted (failing closed, see
/// <see cref="RedactionRelay"/>) and encoded again. Everything it needs is allocated when it is built and
/// reused, so a chunk allocates nothing once the buffers have grown to the longest text held back (a matcher
/// that holds everything makes them grow with the output); the child's unredacted bytes and text are zeroed as soon as they were used. For one thread at a time.
/// </summary>
internal sealed class RedactingPump
{
    private readonly byte[] _read = new byte[4096];
    private readonly char[] _chars;
    private readonly Encoding _encoding;
    private readonly Decoder _decoder;
    private readonly RedactionRelay _relay;
    private readonly ZeroedBuffer<char> _redacted = new();
    private readonly ZeroedBuffer<byte> _encoded = new();

    public RedactingPump(Encoding encoding, IReadOnlyList<StreamReplacement> replacements)
    {
        _encoding = encoding;
        _decoder = encoding.GetDecoder();
        _chars = new char[encoding.GetMaxCharCount(_read.Length)];
        _relay = new RedactionRelay(StreamRedactor.ForRunner(replacements));
        _relay.Reserve(_chars.Length);
        _redacted.Reserve(_chars.Length);
        _encoded.Reserve(_read.Length);
    }

    /// <summary>Where the runner reads the child's next bytes to.</summary>
    public byte[] ReadBuffer => _read;

    /// <summary>The buffer the bytes are decoded to (the tests' view: zero between calls).</summary>
    internal ReadOnlySpan<char> Chars => _chars;

    /// <summary>The redactor's buffers (the tests' view: zero after a failure).</summary>
    internal IEnumerable<ZeroedBuffer<char>> Buffers => _relay.Buffers;

    public bool HasHeld => _relay.HasHeld;

    public ExceptionDispatchInfo? Failure => _relay.Failure;

    /// <summary>
    /// The bytes to write for the first <paramref name="count"/> bytes of <see cref="ReadBuffer"/>; valid until the
    /// next call.
    /// </summary>
    public ReadOnlySpan<byte> Process(int count)
    {
        _redacted.Clear();
        var chars = _chars.Length; // when decoding fails, any of them may be written
        try
        {
            chars = _decoder.GetChars(_read, 0, count, _chars, 0);
            _relay.ProcessChunk(_chars.AsSpan(0, chars), _redacted);
        }
        finally
        {
            _read.AsSpan(0, count).Clear();
            _chars.AsSpan(0, chars).Clear();
        }
        return Encoded();
    }

    /// <summary>The bytes of the held tail, at the end or at a prompt; valid until the next call.</summary>
    public ReadOnlySpan<byte> Release()
    {
        _redacted.Clear();
        _relay.Release(_redacted);
        return Encoded();
    }

    /// <summary>Drops and zeroes everything held, without emitting it. Call it when the stream is done, whatever the end was. (The
    /// bytes of one incomplete character may stay in the decoder, which has no way to zero them.)</summary>
    public void Discard()
    {
        _relay.Discard();
        _redacted.Clear();
        _encoded.Clear();
        _read.AsSpan().Clear();
        _chars.AsSpan().Clear();
        _decoder.Reset();
    }

    public void ThrowIfFailed() => _relay.ThrowIfFailed();

    private ReadOnlySpan<byte> Encoded()
    {
        _encoded.Clear();
        var count = _encoding.GetByteCount(_redacted.Written);
        if (count > 0)
            _encoded.Advance(_encoding.GetBytes(_redacted.Written, _encoded.GetSpan(count)));
        return _encoded.Written;
    }
}
