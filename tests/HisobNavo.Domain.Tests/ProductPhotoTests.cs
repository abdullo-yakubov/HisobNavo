using HisobNavo.Domain.Common;
using HisobNavo.Domain.Inventory;

namespace HisobNavo.Domain.Tests;

public class ProductPhotoTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    internal static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    internal static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16];
    internal static readonly byte[] Webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. "VP8 "u8];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Detects_allowed_formats_by_signature(byte[] data, string expected) =>
        Assert.Equal(expected, ImageFormats.Detect(data));

    public static TheoryData<byte[], string> Formats() => new()
    {
        { Png, "image/png" },
        { Jpeg, "image/jpeg" },
        { Webp, "image/webp" },
    };

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    [InlineData("GIF89a")]
    [InlineData("RIFF....WAVE")]
    [InlineData("")]
    public void Rejects_other_content(string content) =>
        Assert.Null(ImageFormats.Detect(System.Text.Encoding.ASCII.GetBytes(content)));

    [Fact]
    public void Content_type_comes_from_bytes_and_replace_updates_it()
    {
        var photo = new ProductPhoto(Guid.NewGuid(), Guid.NewGuid(), Png, Now);
        Assert.Equal("image/png", photo.ContentType);
        Assert.Equal(Png.Length, photo.SizeBytes);

        photo.Replace(Jpeg, Now.AddMinutes(1));
        Assert.Equal("image/jpeg", photo.ContentType);
        Assert.Equal(Now.AddMinutes(1), photo.UpdatedAt);
    }

    [Fact]
    public void Rejects_empty_oversized_and_unknown_data()
    {
        var oversized = new byte[ProductPhoto.MaxBytes + 1];
        Png.CopyTo(oversized, 0);

        Assert.Equal(ErrorCodes.PhotoInvalid, Assert.Throws<DomainException>(() => new ProductPhoto(Guid.NewGuid(), Guid.NewGuid(), [], Now)).Code);
        Assert.Equal(ErrorCodes.PhotoInvalid, Assert.Throws<DomainException>(() => new ProductPhoto(Guid.NewGuid(), Guid.NewGuid(), oversized, Now)).Code);
        Assert.Equal(ErrorCodes.PhotoInvalid, Assert.Throws<DomainException>(() => new ProductPhoto(Guid.NewGuid(), Guid.NewGuid(), "GIF89a"u8.ToArray(), Now)).Code);
    }
}
