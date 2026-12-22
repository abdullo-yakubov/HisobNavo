using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ProductPhotoTests(ApiFactory factory)
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0x4A, 0x46, 0x49, 0x46];

    private static async Task<ProductDto> CreateProductAsync(HttpClient client)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/catalog/products")
        {
            Content = JsonContent.Create(new SaveProductRequest("Photo product", null, null, "pcs", null, 10m, null, 0m, false, true)),
        };
        msg.Headers.Add(Headers.IdempotencyKey, Guid.NewGuid().ToString());
        var res = await client.SendAsync(msg);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<ProductDto>())!;
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid productId, byte[] data, string declaredType)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue(declaredType);
        form.Add(file, "file", "photo");
        return client.PostAsync(new Uri($"/api/v1/catalog/products/{productId}/photo", UriKind.Relative), form);
    }

    [Fact]
    public async Task Upload_replace_download_and_delete_photo()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var product = await CreateProductAsync(client);
        Assert.Null(product.PhotoUpdatedAt);

        var uploaded = await UploadAsync(client, product.Id, Png, "image/png");
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        Assert.NotNull((await uploaded.Content.ReadFromJsonAsync<ProductDto>())!.PhotoUpdatedAt);

        // Declared type is ignored: the stored type is detected from the bytes.
        Assert.Equal(HttpStatusCode.OK, (await UploadAsync(client, product.Id, Jpeg, "image/png")).StatusCode);
        var photo = await client.GetAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode);
        Assert.Equal("image/jpeg", photo.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", photo.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(Jpeg, await photo.Content.ReadAsByteArrayAsync());

        var listed = (await client.GetFromJsonAsync<PagedResult<ProductDto>>("/api/v1/catalog/products?page=1&pageSize=50"))!;
        Assert.NotNull(listed.Items.Single(p => p.Id == product.Id).PhotoUpdatedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Rejects_svg_and_oversized_files()
    {
        var (client, _) = await factory.RegisterShopAsync();
        var product = await CreateProductAsync(client);

        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();
        var svgRes = await UploadAsync(client, product.Id, svg, "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, svgRes.StatusCode);
        Assert.Contains("photo_invalid", await svgRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var big = new byte[(1024 * 1024) + 1];
        Png.CopyTo(big, 0);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(client, product.Id, big, "image/png")).StatusCode);
    }

    [Fact]
    public async Task Photo_of_another_shop_is_invisible_and_immutable()
    {
        var (ownerA, _) = await factory.RegisterShopAsync("Shop A");
        var (ownerB, _) = await factory.RegisterShopAsync("Shop B");
        var product = await CreateProductAsync(ownerA);
        Assert.Equal(HttpStatusCode.OK, (await UploadAsync(ownerA, product.Id, Png, "image/png")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await ownerB.GetAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(ownerB, product.Id, Jpeg, "image/jpeg")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerB.DeleteAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative))).StatusCode);

        var own = await ownerA.GetAsync(new Uri($"/api/v1/catalog/products/{product.Id}/photo", UriKind.Relative));
        Assert.Equal(Png, await own.Content.ReadAsByteArrayAsync());
    }
}
