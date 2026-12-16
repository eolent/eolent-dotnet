using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;

namespace Eolent.Files.Application;

/// <summary>The content of an upload on its way to the store: it counts and hashes what passes, and stops with 413 at the first byte over the limit. The first bytes are read ahead, so they can be checked before anything is stored.</summary>
public sealed class UploadStream : Stream
{
    private readonly Stream _source;
    private readonly long _limit;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private ReadOnlyMemory<byte> _ahead;

    private UploadStream(Stream source, long limit, ReadOnlyMemory<byte> header)
    {
        _source = source;
        _limit = limit;
        _ahead = header;
        Header = header;
    }

    /// <summary>The first bytes of the content; empty for an empty file.</summary>
    public ReadOnlyMemory<byte> Header { get; }

    /// <summary>How many bytes passed.</summary>
    public long Count { get; private set; }

    /// <summary>The SHA-256 of what passed, in lower-case hexadecimal.</summary>
    public string Checksum() => Convert.ToHexStringLower(_hash.GetCurrentHash());

    /// <summary>Reads the first <paramref name="headerLength"/> bytes of <paramref name="source"/> and returns the stream of the whole content.</summary>
    public static async Task<UploadStream> StartAsync(Stream source, long limit, int headerLength, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var header = new byte[headerLength];
        var read = await source.ReadAtLeastAsync(header, headerLength, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        return new UploadStream(source, limit, header.AsMemory(0, read));
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read;
        if (_ahead.Length > 0)
        {
            read = Math.Min(_ahead.Length, buffer.Length);
            _ahead[..read].CopyTo(buffer);
            _ahead = _ahead[read..];
        }
        else
        {
            read = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        Count += read;
        if (Count > _limit)
        {
            throw EolentException.Of("Eolent.PayloadTooLarge", 413);
        }

        _hash.AppendData(buffer.Span[..read]);
        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("An upload is read asynchronously.");

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
