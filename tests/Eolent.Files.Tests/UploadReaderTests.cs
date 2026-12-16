using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Api;
using Eolent.Kernel.Errors;
using Microsoft.AspNetCore.Http;

namespace Eolent.Files.Tests;

public sealed class UploadReaderTests
{
    private const string Multipart = "multipart/form-data; boundary=b";

    private static async Task<(string? Name, string Content)> ReadAsync(string body, string contentType = Multipart)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = contentType;
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var upload = await UploadReader.ReadAsync(request, CancellationToken.None);
        using var content = new MemoryStream();
        await upload.Content.CopyToAsync(content);
        return (upload.Name, Encoding.UTF8.GetString(content.ToArray()));
    }

    private static string Part(string disposition, string text) => $"--b\r\nContent-Disposition: form-data; {disposition}\r\n\r\n{text}\r\n";

    [Theory]
    [InlineData("name=\"file\"; filename=\"a.txt\"", "a.txt")]
    [InlineData("name=file; filename=a.txt", "a.txt")]
    [InlineData("name=\"file\"; filename=\"Příloha.txt\"", "Příloha.txt")]
    [InlineData("name=\"file\"; filename=\"C:\\temp\\note.txt\"", "C:\\temp\\note.txt")]
    [InlineData("name=\"file\"; filename=\"say %22yes%22.txt\"", "say \"yes\".txt")]
    [InlineData("name=\"file\"; filename=\"x.txt\"; filename*=UTF-8''P%C5%99%C3%ADloha.txt", "Příloha.txt")]
    [InlineData("name=\"file\"", null)]
    public async Task The_name_is_the_one_the_client_gave(string disposition, string? name)
        => Assert.Equal((name, "hello\r\nworld"), await ReadAsync(Part(disposition, "hello\r\nworld") + "--b--\r\n"));

    [Fact]
    public async Task A_message_that_is_not_one_file_is_refused()
    {
        const string File = "name=\"file\"; filename=\"a.txt\"";
        await RefusedAsync("Eolent.Validation.Malformed", "{}", "application/json");
        await RefusedAsync("Eolent.Validation.Malformed", "x", "multipart/form-data");
        await RefusedAsync("Eolent.Validation.Malformed", string.Empty);
        await RefusedAsync("Eolent.Validation.Malformed", Part(File, "cut off").TrimEnd());
        await RefusedAsync("Eolent.Validation.Required", "--b--\r\n");
        await RefusedAsync("Eolent.Validation.Required", Part("name=\"document\"; filename=\"a.txt\"", "x") + "--b--\r\n");
        await RefusedAsync("Eolent.Validation.Invalid", Part(File, "x") + Part(File, "y") + "--b--\r\n");
        await RefusedAsync("Eolent.Validation.Invalid", Part(File, "x") + Part("name=\"note\"", "y") + "--b--\r\n");
    }

    private static async Task RefusedAsync(string code, string body, string contentType = Multipart)
    {
        var item = Assert.Single((await Assert.ThrowsAsync<EolentValidationException>(() => ReadAsync(body, contentType))).Items);
        Assert.Equal((code, "/file"), (item.Code, item.BodyPath));
    }
}
