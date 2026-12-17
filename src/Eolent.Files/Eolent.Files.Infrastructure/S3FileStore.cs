using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Eolent.Files.Application;

namespace Eolent.Files.Infrastructure;

/// <summary>
/// Content in an S3-compatible bucket: the key is the tenant id and the random id, under an optional prefix (spec/files.md section 4). Nothing from a person's file name is ever part of a key, and no link
/// with a token is handed out: content passes through the application. The bucket is not part of the database backup, so it needs its own versioning (the deployment guide says how).
/// </summary>
public sealed class S3FileStore : IFileStore, IDisposable
{
    private readonly S3Options _options;
    private readonly IAmazonS3 _client;
    private readonly string _prefix;

    // Content below this goes in one request, more in parts of this size (more than the 5 MiB that S3 asks for): the behaviour is fixed here and not left to the SDK's defaults.
    internal const long PartSize = 8 * 1024 * 1024;

    /// <summary>Creates the store from <paramref name="options"/> (<c>Eolent:Files:S3</c>).</summary>
    public S3FileStore(FilesOptions options)
        : this(options?.S3 ?? throw new InvalidOperationException("Eolent:Files:S3:Bucket is not set."), null)
    {
    }

    internal S3FileStore(S3Options options, IAmazonS3? client)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _prefix = string.IsNullOrWhiteSpace(options.Prefix) ? string.Empty : options.Prefix.Trim('/') + "/";
        _client = client ?? CreateClient(options);
    }

    /// <inheritdoc />
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var key = _prefix + ".probe-" + Guid.NewGuid().ToString("N");
        try
        {
            try
            {
                await _client.PutObjectAsync(new PutObjectRequest { BucketName = _options.Bucket, Key = key, ContentBody = "1" }, cancellationToken).ConfigureAwait(false);
                using var response = await _client.GetObjectAsync(_options.Bucket, key, cancellationToken).ConfigureAwait(false);
                await response.ResponseStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Whatever failed above, the probe object does not stay in the bucket (this removes nothing when it was never written).
                await _client.DeleteObjectAsync(_options.Bucket, key, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is AmazonClientException or AmazonServiceException or HttpRequestException)
        {
            throw new InvalidOperationException($"The bucket of the files \"{_options.Bucket}\" (Eolent:Files:S3) cannot be written, read and cleaned: {exception.Message}", exception);
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var objectKey = KeyOf(key);

        // Small content in one request, large content in parts; the stream is read by the transfer utility, so a client that goes away surfaces as the exception of the read, not of the store.
        using var transfer = new TransferUtility(_client, new TransferUtilityConfig { MinSizeBeforePartUpload = PartSize });
        try
        {
            await transfer.UploadAsync(new TransferUtilityUploadRequest { BucketName = _options.Bucket, Key = objectKey, InputStream = content, AutoCloseStream = false, PartSize = PartSize }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AmazonClientException or AmazonServiceException or HttpRequestException)
        {
            throw Failed("stored", exception);
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var objectKey = KeyOf(key);
        try
        {
            var response = await _client.GetObjectAsync(_options.Bucket, objectKey, cancellationToken).ConfigureAwait(false);
            return new ResponseStream(response);
        }
        // Only a missing object is a missing file: a 404 for the bucket (NoSuchBucket) is a failure of the store, which the operator must hear about.
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == "NoSuchKey")
        {
            return null;
        }
        catch (Exception exception) when (exception is AmazonClientException or AmazonServiceException or HttpRequestException)
        {
            throw Failed("opened", exception);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var objectKey = KeyOf(key);
        try
        {
            await _client.DeleteObjectAsync(_options.Bucket, objectKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AmazonClientException or AmazonServiceException or HttpRequestException)
        {
            throw Failed("removed", exception);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContent> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? token = null;
        do
        {
            ListObjectsV2Response page;
            try
            {
                page = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = _prefix, ContinuationToken = token }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AmazonClientException or AmazonServiceException or HttpRequestException)
            {
                throw Failed("listed", exception);
            }

            foreach (var item in page.S3Objects ?? [])
            {
                // Only what this class wrote: anything else in the bucket is somebody else's and is never listed, so never cleaned up.
                var rest = item.Key.Length > _prefix.Length ? item.Key[_prefix.Length..] : string.Empty;
                var slash = rest.IndexOf('/', StringComparison.Ordinal);
                if (slash > 0 && StorageKeys.Of(rest[..slash], rest[(slash + 1)..]) is { } key)
                {
                    yield return new StoredContent(key, new DateTimeOffset(item.LastModified ?? DateTime.UtcNow, TimeSpan.Zero));
                }
            }

            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (token is not null);
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    private string KeyOf(string key)
    {
        var (tenant, name) = StorageKeys.Split(key);
        return _prefix + tenant + "/" + name;
    }

    private static AmazonS3Client CreateClient(S3Options options)
    {
        // Stores that speak S3 but are not AWS often refuse the checksums that the newer SDK adds by default, so they are sent only where required.
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.PathStyle,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrWhiteSpace(options.Endpoint))
        {
            config.ServiceURL = options.Endpoint;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(options.Region) ? "us-east-1" : options.Region;
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        return string.IsNullOrWhiteSpace(options.AccessKey)
            ? new AmazonS3Client(config)
            : new AmazonS3Client(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
    }

    private static FileStoreException Failed(string what, Exception exception) => new($"Content could not be {what} in the S3 bucket of the files.", exception);

    /// <summary>The content stream; the response goes with it.</summary>
    private sealed class ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => response.ContentLength;

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
