namespace DiskPlugin;

internal sealed record Member(string Path, long Length, Func<Stream> OpenRead, bool IsDirectory = false);
internal sealed record ArchiveView(IReadOnlyList<Member> Members, bool CanRewrite);

internal static class Streams {
    internal static void CopyExactly(Stream source, Stream output, long length, Action check) {
        if (length < 0) {
            throw new InvalidDataException("Negative entry length.");
            }
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try {
            while (length > 0) {
                check();
                int count = source.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                if (count == 0) {
                    throw new EndOfStreamException("An archive member ended before its declared length.");
                    }
                output.Write(buffer, 0, count);
                length -= count;
                }
            check();
            }
        finally {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

// A bounded view with its own cursor. Multiple members can use the same backing file.
internal sealed class SliceStream : Stream {
    private readonly Stream _source;
    private readonly long _start;
    private readonly long _length;
    private long _position;
    internal SliceStream(Stream source, long offset, long length) {
        if (!source.CanSeek || offset < 0 || length < 0 || offset > source.Length - length) {
            throw new InvalidDataException("A data range exceeds the backing stream.");
            }
        _source = source;
        _start = offset;
        _length = length;
        }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position {
        get => _position;
        set {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
            }
        }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        if (_position >= Length || buffer.IsEmpty) {
            return 0;
            }
        int count = (int)Math.Min(buffer.Length, Length - _position);
        lock (_source) {
            _source.Position = _start + _position;
            int read = _source.Read(buffer[..count]);
            if (read == 0) {
                throw new EndOfStreamException("The backing stream was truncated.");
                }
            _position += read;
            return read;
            }
        }
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin switch {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
        return Position;
        }
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    }
