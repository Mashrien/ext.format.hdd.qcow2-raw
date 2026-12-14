namespace DiskPlugin;

// The session owns the archive file for the full lifetime of this preview.
// For sequential codecs, a backward seek reopens the member and decodes forward.
internal sealed class EntryReader : IDisposable {
    private readonly ArchiveSession _session;
    private readonly Member _member;
    private Stream _input;
    private long _position;
    private readonly RequestCancellation _scope;

    internal EntryReader(ArchiveSession session, Member member, RequestCancellation scope) {
        _scope = scope;
        _session = session;
        _member = member;
        _input = member.OpenRead();
        }

    internal int ReadAt(long offset, Span<byte> destination, Cancellation cancellation) {
        lock (this) {
            // Native callback/state belong only to the current ABI invocation.
            _scope.Current = cancellation;
            try {
                return ReadRange(offset, destination, cancellation);
                }
            finally {
                _scope.Current = default;
                }
            }
        }

    private int ReadRange(long offset, Span<byte> destination, Cancellation cancellation) {
        cancellation.Check();
        if (offset >= _member.Length || destination.IsEmpty) {
            return 0;
            }
        if (_input.CanSeek) {
            _input.Position = offset;
            }
        else {
            if (offset < _position) {
                _input.Dispose();
                _input = _member.OpenRead();
                _position = 0;
                }
            Streams.CopyExactly(_input, Stream.Null, offset - _position, cancellation.Check);
            }
        _position = offset;
        int remaining = (int)Math.Min(_member.Length - offset, destination.Length);
        int read = 0;
        while (read < remaining) {
            cancellation.Check();
            int count = _input.Read(destination.Slice(read, Math.Min(128 * 1024, remaining - read)));
            if (count == 0) {
                throw new EndOfStreamException();
                }
            _position += count;
            read += count;
            }
        if (_position == _member.Length && _input.ReadByte() != -1) {
            throw new InvalidDataException("Decoded data exceeds the member length.");
            }
        return read;
        }

    public void Dispose() {
        try {
            _input.Dispose();
            }
        finally {
            _session.Dispose();
            }
        }
    }


// Member factories can retain this managed check across preview calls. They never
// retain a pointer to a cancellation state after its owner has returned.
internal sealed class RequestCancellation {
    internal Cancellation Current { get; set; }
    internal void Check() => Current.Check();
    }
