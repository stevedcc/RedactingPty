using System.Runtime.ExceptionServices;

namespace RedactingPty;

/// <summary>
/// A runner's redactor, failing closed. If the redactor (or a matcher it calls) throws, the held tail
/// and the failing chunk are discarded, <see cref="FailureMarker"/> is written once in their place,
/// every later call writes nothing (the runner keeps draining the child's output, so the child never
/// blocks on a full PTY or pipe, but nothing after the failure point is written), and
/// <see cref="ThrowIfFailed"/> rethrows the exception once the child has exited.
/// </summary>
internal sealed class RedactionRelay(StreamRedactor redactor)
{
    /// <summary>Written in place of everything from the failing chunk on. It quotes no output.</summary>
    public const string FailureMarker = "[output truncated: redaction failed]";

    private ExceptionDispatchInfo? _failure;

    /// <summary>The failure, if the redactor threw.</summary>
    public ExceptionDispatchInfo? Failure => _failure;

    /// <summary>Whether the redactor holds text back (never after a failure: nothing will be released).</summary>
    public bool HasHeld => _failure is null && redactor.HasHeld;

    /// <summary>The redactor's buffers, for the tests.</summary>
    internal IEnumerable<ZeroedBuffer<char>> Buffers => redactor.Buffers;

    /// <summary>Makes room for a chunk of <paramref name="chunk"/> characters.</summary>
    public void Reserve(int chunk) => redactor.Reserve(chunk);

    /// <summary>Adds the chunk's redacted text to <paramref name="output"/>.</summary>
    public void ProcessChunk(ReadOnlySpan<char> chunk, ZeroedBuffer<char> output)
    {
        if (_failure is not null)
            return;
        var written = output.Length;
        try
        {
            redactor.ProcessChunk(chunk, output);
        }
        // Any exception: a matcher is caller code and may throw anything. It is not swallowed: it is
        // kept and rethrown after the child exits; until then no further output is written.
        catch (Exception ex)
        {
            Fail(ex, output, written);
        }
    }

    /// <summary>Adds the held tail, redacted, to <paramref name="output"/>: at the end, or at a prompt.</summary>
    public void Release(ZeroedBuffer<char> output)
    {
        if (_failure is not null)
            return;
        var written = output.Length;
        try
        {
            redactor.Release(output);
        }
        catch (Exception ex) // as in ProcessChunk
        {
            Fail(ex, output, written);
        }
    }

    /// <summary>Drops and zeroes everything the redactor holds.</summary>
    public void Discard() => redactor.Discard();

    /// <summary>Rethrows the redactor's exception, if there was one, with its original stack.</summary>
    public void ThrowIfFailed() => _failure?.Throw();

    private void Fail(Exception exception, ZeroedBuffer<char> output, int written)
    {
        _failure = ExceptionDispatchInfo.Capture(exception);
        redactor.Discard();
        output.Truncate(written);
        output.Append(FailureMarker);
        output.Append(Environment.NewLine);
    }
}
