using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class ProductImageTests(AuthDatabaseFixture fixture)
{
    [Fact]
    public async Task UploadDecodesImageAddsVersionedMetadataAndSupportsPublicReadAndDeletion()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var customer = await host.SignInAsync("user1");
        using var guest = host.CreateClient();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var basePath = $"{Products}/{product.Id}/images";
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "DemoImages", "101.webp"));

        await Problem(await Upload(customer, basePath, product.ETag!, bytes), HttpStatusCode.Forbidden, "forbidden");
        await Problem(await Upload(admin, basePath, product.ETag!, "not an image"u8.ToArray()), HttpStatusCode.UnsupportedMediaType, "invalid_image");
        var image = await Read(await Upload(admin, basePath, product.ETag!, bytes), HttpStatusCode.Created);
        Assert.NotEqual(product.ETag, image.ETag);
        var url = image.Body.GetProperty("url").GetString();
        using var content = await guest.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal("image/webp", content.Content.Headers.ContentType?.MediaType);
        var detail = await Read(await guest.GetAsync($"/api/v1/products/{product.Id}"));
        Assert.Equal(image.Id, detail.Body.GetProperty("images")[0].GetProperty("id").GetGuid());
        using var deletion = await Delete(admin, $"{basePath}/{image.Id}", image.ETag);
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
        using var missing = await guest.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, string url, string etag, byte[] image)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(image);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
        form.Add(content, "file", "original.webp");
        request.Content = form;
        return await client.SendAsync(request);
    }
}
