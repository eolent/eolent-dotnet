using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Eolent.Files.Application;
using Eolent.Files.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Eolent.Files.Tests;

/// <summary>One real S3-compatible server (Adobe S3Mock, Apache-2.0, in Docker through Testcontainers) for the tests of the S3 store.</summary>
public sealed class S3Fixture : IAsyncLifetime
{
    private const int Port = 9090;
    private readonly IContainer _container = new ContainerBuilder("adobe/s3mock:5.2.3")
        .WithPortBinding(Port, true)
        .WithEnvironment("COM_ADOBE_TESTING_S3MOCK_STORE_INITIAL_BUCKETS", "files-test")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Started S3MockApplication"))
        .Build();

    public string Endpoint => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public S3FileStore Store(string? prefix = null, string bucket = "files-test") => new(new S3Options
    {
        Bucket = bucket,
        Endpoint = Endpoint,
        Region = "us-east-1",
        Prefix = prefix,
        PathStyle = true,
        AccessKey = "test",
        SecretKey = "test",
    }, null);
}

[Trait("Category", "Database")]
public sealed class S3FileStoreTests(S3Fixture fixture) : IClassFixture<S3Fixture>
{
    private static string NewKey() => Guid.NewGuid().ToString("N") + "/" + Guid.NewGuid().ToString("N");

    private static async Task<string> ReadAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task Content_is_written_read_listed_and_deleted()
    {
        using var store = fixture.Store();
        await store.CheckAsync(default);
        var key = NewKey();

        await store.WriteAsync(key, new MemoryStream(Encoding.UTF8.GetBytes("signed contract")), default);

        await using (var opened = await store.OpenReadAsync(key, default))
        {
            Assert.NotNull(opened);
            Assert.Equal("signed contract", await ReadAsync(opened));
        }

        var listed = new List<StoredContent>();
        await foreach (var item in store.ListAsync(default))
        {
            listed.Add(item);
        }

        var found = Assert.Single(listed, c => c.Key == key);
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - found.StoredAt).TotalMinutes) < 10);

        await store.DeleteAsync(key, default);
        Assert.Null(await store.OpenReadAsync(key, default));
        await store.DeleteAsync(key, default);
    }

    [Fact]
    public async Task Content_larger_than_one_part_is_stored_in_parts_and_read_back_whole()
    {
        using var store = fixture.Store();
        var bytes = new byte[20 * 1024 * 1024];
        new Random(7).NextBytes(bytes);
        var key = NewKey();

        // A stream that cannot seek and has no length, like the body of an upload.
        await store.WriteAsync(key, new ForwardOnly(bytes), default);

        // The object was made of parts: the tag of a multipart object ends with the number of its parts.
        using (var raw = RawClient())
        {
            var head = await raw.GetObjectMetadataAsync("files-test", key);
            Assert.True(head.ETag.Contains('-', StringComparison.Ordinal));
        }

        await using var opened = await store.OpenReadAsync(key, default);
        Assert.NotNull(opened);
        using var copy = new MemoryStream();
        await opened.CopyToAsync(copy);
        Assert.True(bytes.AsSpan().SequenceEqual(copy.ToArray()));
        await store.DeleteAsync(key, default);
    }

    [Fact]
    public async Task An_upload_that_fails_half_way_leaves_no_object_and_no_incomplete_upload()
    {
        using var store = fixture.Store();
        var key = NewKey();
        await Assert.ThrowsAnyAsync<Exception>(() => store.WriteAsync(key, new FailsAfter(24 * 1024 * 1024), default));

        Assert.Null(await store.OpenReadAsync(key, default));
        using var raw = RawClient();
        var open = await raw.ListMultipartUploadsAsync(new Amazon.S3.Model.ListMultipartUploadsRequest { BucketName = "files-test" });
        Assert.DoesNotContain(open.MultipartUploads ?? [], u => u.Key.EndsWith(key[33..], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_prefix_keeps_the_content_apart_and_what_is_not_ours_is_never_listed()
    {
        using var plain = fixture.Store();
        using var inA = fixture.Store("tenant-a");
        using var inB = fixture.Store("tenant-b/");
        var key = NewKey();
        await inA.WriteAsync(key, new MemoryStream([1, 2, 3]), default);

        Assert.Null(await inB.OpenReadAsync(key, default));
        Assert.Null(await plain.OpenReadAsync(key, default));
        Assert.DoesNotContain(await inB.ListAsync(default).ToListAsync(), c => c.Key == key);
        Assert.Contains(await inA.ListAsync(default).ToListAsync(), c => c.Key == key);

        // Somebody else's object in the same place: the store neither lists nor touches it.
        using var raw = new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials("test", "test"), new Amazon.S3.AmazonS3Config { ServiceURL = fixture.Endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        await raw.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest { BucketName = "files-test", Key = "tenant-a/report.txt", ContentBody = "not ours" });
        try
        {
            Assert.DoesNotContain(await inA.ListAsync(default).ToListAsync(), c => c.Key.Contains("report", StringComparison.Ordinal));
        }
        finally
        {
            await raw.DeleteObjectAsync("files-test", "tenant-a/report.txt");
        }

        await inA.DeleteAsync(key, default);
    }

    [Fact]
    public async Task A_missing_bucket_is_a_failure_of_the_store_and_not_a_missing_file()
    {
        using var store = fixture.Store(bucket: "no-such-bucket");
        await Assert.ThrowsAsync<FileStoreException>(() => store.OpenReadAsync(NewKey(), default));
    }

    [Fact]
    public async Task A_key_that_is_not_ours_is_refused()
    {
        using var store = fixture.Store();
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadAsync("../secret", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("a/b", new MemoryStream([1]), default));
    }

    [Fact]
    public async Task The_check_stops_the_start_when_the_bucket_is_missing()
    {
        using var store = fixture.Store(bucket: "no-such-bucket");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CheckAsync(default));
        Assert.Contains("no-such-bucket", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_that_cannot_be_reached_is_a_failure_of_the_store()
    {
        using var store = new S3FileStore(new S3Options { Bucket = "files-test", Endpoint = "http://127.0.0.1:1", Region = "us-east-1", PathStyle = true, AccessKey = "test", SecretKey = "test" }, null);
        await Assert.ThrowsAsync<FileStoreException>(() => store.DeleteAsync(NewKey(), default));
    }

    [Fact]
    public void A_folder_and_a_bucket_together_are_refused_and_the_bucket_is_read_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Eolent:Files:S3:Bucket"] = "b",
            ["Eolent:Files:S3:PathStyle"] = "true",
            ["Eolent:Files:Folder"] = "/data/files",
        }).Build();
        var options = FilesOptions.From(configuration);
        Assert.True(options.S3!.PathStyle);
        Assert.Throws<InvalidOperationException>(options.Validate);

        options.Folder = null;
        options.Validate();
        options.S3.AccessKey = "only-one";
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    private Amazon.S3.AmazonS3Client RawClient() => new(new Amazon.Runtime.BasicAWSCredentials("test", "test"), new Amazon.S3.AmazonS3Config { ServiceURL = fixture.Endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

    // A body that goes away after some bytes, like a client that drops the connection.
    private sealed class FailsAfter(int bytes) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= bytes)
            {
                throw new IOException("The client went away.");
            }

            var n = Math.Min(count, Math.Min(bytes - _position, 65536));
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ForwardOnly(byte[] bytes) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, Math.Min(bytes.Length - _position, 65536));
            Array.Copy(bytes, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal static class AsyncEnumerableExtensions
{
    public static async Task<List<T>> ToListAsync<T>(this IAsyncEnumerable<T> source, System.Threading.CancellationToken token = default)
    {
        var list = new List<T>();
        await foreach (var item in source.WithCancellation(token))
        {
            list.Add(item);
        }

        return list;
    }
}
