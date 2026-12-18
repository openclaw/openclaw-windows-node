// Reads newline-delimited requests with a hard per-line character bound.
//
// Usage:
//   var reader = new BoundedLineReader(input, limits.MaxRequestChars);
//   var line = await reader.ReadLineAsync(ct);
//   if (line.Kind == LineKind.EndOfStream) { /* owner closed stdin */ }
//
// An oversized line is consumed through its newline and reported once as TooLong, so one bad
// request cannot desynchronize the following requests or grow memory without bound.
using System.Text;

namespace OpenClaw.WindowsAi.Helper.Protocol;

internal enum LineKind
{
    Line,
    TooLong,
    EndOfStream,
}

internal readonly record struct LineReadResult(LineKind Kind, string Text);

internal sealed class BoundedLineReader(TextReader reader, int maxChars)
{
    private const int BufferChars = 4096;
    private readonly char[] _buffer = new char[BufferChars];
    private readonly StringBuilder _line = new();
    private int _position;
    private int _length;
    private bool _endOfStream;

    public async ValueTask<LineReadResult> ReadLineAsync(CancellationToken cancellationToken)
    {
        _line.Clear();
        var tooLong = false;
        var sawData = false;
        while (true)
        {
            if (_position == _length)
            {
                if (_endOfStream)
                    return new LineReadResult(LineKind.EndOfStream, string.Empty);
                _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0)
                {
                    _endOfStream = true;
                    if (!sawData)
                        return new LineReadResult(LineKind.EndOfStream, string.Empty);
                    return Complete(tooLong);
                }
            }

            sawData = true;
            var newline = Array.IndexOf(_buffer, '\n', _position, _length - _position);
            var end = newline < 0 ? _length : newline;
            var count = end - _position;
            if (!tooLong)
            {
                if (_line.Length + count > maxChars)
                {
                    tooLong = true;
                    _line.Clear();
                }
                else
                {
                    _line.Append(_buffer, _position, count);
                }
            }

            _position = newline < 0 ? _length : newline + 1;
            if (newline >= 0)
                return Complete(tooLong);
        }
    }

    private LineReadResult Complete(bool tooLong)
    {
        if (tooLong)
            return new LineReadResult(LineKind.TooLong, string.Empty);
        if (_line.Length > 0 && _line[^1] == '\r')
            _line.Length--;
        return new LineReadResult(LineKind.Line, _line.ToString());
    }
}
