using System.Buffers;

namespace RedactingPty;

/// <summary>
/// Stateful, streaming redactor for PTY/pipe output. Maintains a sliding-window overlap
/// between successive chunks so find-strings that straddle a read-buffer boundary are
/// still caught.
///
/// Usage pattern:
/// <code>
///   var r = new StreamRedactor(replacements);
///   foreach (var chunk in readLoop)
///       emit(r.ProcessChunk(chunk));
///   emit(r.Flush());
/// </code>
/// The methods that take an <see cref="IBufferWriter{T}"/> give the same output without allocating, once the
/// buffers have grown to the longest text held back (with a matcher that holds everything they grow on). The redactor keeps unredacted text in its own buffers
/// only, and zeroes each part as soon as it has left them.
/// </summary>
public sealed partial class StreamRedactor
{
    private readonly StreamReplacement[] _replacements;
    private readonly int _overlap;
    // The held tail between calls; during one, the window: the tail and the chunk after it.
    private readonly ZeroedBuffer<char> _window = new();
    // The successive replacements' texts (the path without matchers), used only while something is replaced.
    private readonly ZeroedBuffer<char> _replaced = new();
    private readonly ZeroedBuffer<char> _replacedNext = new();
    // The string methods' result.
    private readonly ZeroedBuffer<char> _text = new();

    /// <summary>Builds a redactor for the given <paramref name="replacements"/> (applied longest-<c>Find</c>-first).</summary>
    public StreamRedactor(IReadOnlyList<StreamReplacement> replacements)
    {
        ArgumentNullException.ThrowIfNull(replacements);
        foreach (var r in replacements)
        {
            if (r is null)
                throw new ArgumentException("Replacement entries must not be null.", nameof(replacements));
            if (r.Find is null || r.Replace is null)
                throw new ArgumentException("StreamReplacement.Find and .Replace must not be null (use \"\" for an inert entry).", nameof(replacements));
        }

        // Defensive longest-Find-first sort: a shorter Find that shares a prefix with a
        // longer one must not clobber it. Callers typically pass a pre-sorted list, but
        // re-sorting is cheap and makes the class safe to use standalone.
        _replacements = [.. replacements.OrderByDescending(r => r.Find.Length)];
        // Retain (longestFind - 1) chars between chunks: the minimum overlap that guarantees
        // any single find-string, split at any position, is still seen in full.
        _overlap = _replacements.Length > 0 ? Math.Max(0, _replacements[0].Find.Length - 1) : 0;
    }

    /// <summary>
    /// Incorporates the next decoded chunk and returns the redacted prefix that is safe to emit.
    /// The tail (up to <c>overlap</c> chars) is held back and prepended to the next chunk.
    /// </summary>
    public string ProcessChunk(string chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ProcessChunk(chunk, _text);
        return TakeText();
    }

    /// <summary>
    /// As <see cref="ProcessChunk(string)"/>, writing the redacted prefix to <paramref name="output"/>.
    /// Nothing is written when a matcher throws: the chunk is dropped and the tail stays as it was. The same goes for the
    /// chunk and the tail when <paramref name="output"/> throws, which may then have taken a part of the text.
    /// </summary>
    public void ProcessChunk(ReadOnlySpan<char> chunk, IBufferWriter<char> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var held = _window.Length;
        var done = false;
        _window.Append(chunk);
        try
        {
            var safe = _matchers is null ? SafeLength(_window.Written) : SafeLengthWithMatchers(_window.Written);
            Emit(safe, output);
            _window.RemoveStart(safe);
            done = true;
        }
        finally
        {
            if (!done)
                _window.Truncate(held);
        }
    }

    /// <summary>
    /// Flushes the retained tail after the last chunk. Must be called once at EOF.
    /// </summary>
    public string Flush() => Release();

    /// <summary>As <see cref="Flush()"/>, writing to <paramref name="output"/>.</summary>
    public void Flush(IBufferWriter<char> output) => Release(output);

    /// <summary>Makes room for a chunk of <paramref name="chunk"/> characters after the tail the replacements need (a matcher may hold more).</summary>
    internal void Reserve(int chunk) => _window.Reserve(checked(chunk + _overlap));

    /// <summary>Drops and zeroes everything held; nothing of it is emitted.</summary>
    internal void Discard()
    {
        _window.Clear();
        _replaced.Clear();
        _replacedNext.Clear();
        _text.Clear();
    }

    /// <summary>The buffers, for the tests that check nothing is left in them.</summary>
    internal IEnumerable<ZeroedBuffer<char>> Buffers => [_window, _replaced, _replacedNext, _text];

    private string TakeText()
    {
        var text = new string(_text.Written);
        _text.Clear();
        return text;
    }

    /// <summary>Writes the window's first <paramref name="length"/> characters, redacted.</summary>
    private void Emit(int length, IBufferWriter<char> output)
    {
        if (_matchers is null)
            WriteReplaced(_window.Written[..length], output);
        else
            WriteMasked(_window.Written, length, output);
    }

    private int SafeLength(ReadOnlySpan<char> window)
    {
        var safeLen = Math.Max(0, window.Length - _overlap);

        // A find-string may start before safeLen and end after it (a "straddling" match):
        // the naive split would divide it across the emit/tail boundary so neither half
        // is seen in full. Fix: pull safeLen back to the start of the straddling match.
        // Because we advance idx++ past the current match start before continuing, a
        // second straddler beginning one character later in the same scan pass would be
        // missed. The outer do/while loop re-scans from scratch after any pull-back,
        // catching those newly-exposed straddlers. Iteration terminates because safeLen
        // is non-increasing and is bounded below by 0.
        bool adjusted;
        do
        {
            adjusted = false;
            foreach (var r in _replacements)
            {
                if (r.Find.Length == 0) continue;
                for (var idx = IndexOf(window, r.Find, 0); idx >= 0; idx = IndexOf(window, r.Find, idx + 1))
                {
                    if (idx < safeLen && idx + r.Find.Length > safeLen)
                    {
                        safeLen  = idx;
                        adjusted = true;
                    }
                }
            }
        } while (adjusted);

        // Don't split a UTF-16 surrogate pair at the emit boundary.
        if (safeLen > 0 && safeLen < window.Length &&
            char.IsHighSurrogate(window[safeLen - 1]) && char.IsLowSurrogate(window[safeLen]))
            safeLen--;
        return safeLen;
    }

    /// <summary>The first ordinal occurrence of <paramref name="find"/> at or after <paramref name="from"/>, or -1.</summary>
    private static int IndexOf(ReadOnlySpan<char> text, string find, int from)
    {
        if (from >= text.Length)
            return -1;
        var at = text[from..].IndexOf(find);
        return at < 0 ? -1 : from + at;
    }

    /// <summary>
    /// <paramref name="text"/> with each Find replaced in turn, a later one over the earlier ones' result
    /// (as successive <see cref="string.Replace(string, string)"/> calls); copied straight when none occurs.
    /// </summary>
    private void WriteReplaced(ReadOnlySpan<char> text, IBufferWriter<char> output)
    {
        var (current, next) = (_replaced, _replacedNext);
        try
        {
            foreach (var r in _replacements)
            {
                if (r.Find.Length == 0) continue;
                var at = text.IndexOf(r.Find);
                if (at < 0) continue;
                next.Clear();
                do
                {
                    next.Append(text[..at]);
                    next.Append(r.Replace);
                    text = text[(at + r.Find.Length)..];
                    at = text.IndexOf(r.Find);
                } while (at >= 0);
                next.Append(text);
                (current, next) = (next, current);
                text = current.Written;
            }
            output.Write(text);
        }
        finally
        {
            _replaced.Clear();
            _replacedNext.Clear();
        }
    }
}
