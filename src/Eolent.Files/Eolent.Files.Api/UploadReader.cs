using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Application;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Eolent.Files.Api;

/// <summary>Reads the one file of a multipart message as it arrives, without keeping it in memory. A message that is anything else is <c>400</c> with the pointer <c>/file</c> (spec/files.md section 2).</summary>
internal static class UploadReader
{
    private const string Part = "file";

    /// <summary>The name and the content of the file. What follows the file is checked when its content ends, so a second part fails the reading of the content.</summary>
    public static async Task<FileUpload> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var boundary = MediaTypeHeaderValue.TryParse(request.ContentType, out var type) && type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            ? HeaderUtilities.RemoveQuotes(type.Boundary).Value
            : null;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200)
        {
            throw Refused("Eolent.Validation.Malformed");
        }

        var reader = new MultipartReader(boundary, request.Body);
        var section = await NextAsync(reader, cancellationToken).ConfigureAwait(false) ?? throw Refused("Eolent.Validation.Required");
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || HeaderUtilities.RemoveQuotes(disposition.Name) != Part)
        {
            throw Refused("Eolent.Validation.Required");
        }

        // filename* is the exact name where a client sends it. A browser sends filename with three characters encoded (the HTML standard, multipart/form-data encoding algorithm).
        var name = disposition.FileNameStar.HasValue
            ? disposition.FileNameStar.Value
            : HeaderUtilities.RemoveQuotes(disposition.FileName).Value?.Replace("%22", "\"", StringComparison.Ordinal).Replace("%0D", "\r", StringComparison.Ordinal).Replace("%0A", "\n", StringComparison.Ordinal);
        return new FileUpload(name, new OnlyPart(section.Body, reader));
    }

    private static async Task<MultipartSection?> NextAsync(MultipartReader reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsMalformed(exception))
        {
            throw Refused("Eolent.Validation.Malformed");
        }
    }

    // The reader says "unexpected end" and "limit exceeded" with these types; the web server's own refusals (too large, a client that is too slow) keep their status.
    private static bool IsMalformed(Exception exception) => exception is InvalidDataException || (exception is IOException and not BadHttpRequestException && exception.InnerException is null);

    private static EolentValidationException Refused(string code) => new([new ValidationItem(code, "/" + Part)]);

    private sealed class OnlyPart(Stream part, MultipartReader reader) : Stream
    {
        private bool _ended;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_ended || buffer.IsEmpty)
            {
                return 0;
            }

            int read;
            try
            {
                read = await part.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsMalformed(exception))
            {
                throw Refused("Eolent.Validation.Malformed");
            }

            if (read == 0)
            {
                _ended = true;
                if (await NextAsync(reader, cancellationToken).ConfigureAwait(false) is not null)
                {
                    throw Refused("Eolent.Validation.Invalid");
                }
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("An upload is read asynchronously.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
