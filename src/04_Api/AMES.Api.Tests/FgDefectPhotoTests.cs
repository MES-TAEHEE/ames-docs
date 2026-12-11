using AMES.Api.Endpoints;
using AMES.Contracts.Dto;
using Xunit;

namespace AMES.Api.Tests;

public sealed class FgDefectPhotoTests
{
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6Z9sAAAAASUVORK5CYII=");

    [Fact]
    public void Accepts_png_evidence() => Assert.Equal("png", FgDefectPhotos.Validate(Png, "image/png"));

    [Fact]
    public void Rejects_forged_mime_type_and_non_image_payload()
    {
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate(Png, "image/jpeg"));
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate(new byte[50], "image/png"));
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate(System.Text.Encoding.UTF8.GetBytes("<svg onload='alert(1)'></svg>"), "image/svg+xml"));
    }

    [Fact]
    public void Validates_all_attachments_and_caps_the_batch_at_five()
    {
        var image = new PdaFgDefectPhoto(Png, "image/png");
        var request = new PdaFgDefectRequest(Guid.NewGuid(), "LOT", "PART", 1, null, null, "Scratch",
            image.Bytes, image.ContentType, [image, image, image, image]);
        FgDefectPhotos.ValidateBatch(request);
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.ValidateBatch(request with
            { AdditionalPhotos = [image, image, image, image, image] }));
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.ValidateBatch(request with
            { AdditionalPhotos = [image with { ContentType = "image/jpeg" }] }));
    }

    [Fact]
    public void Requires_evidence_with_a_bounded_size()
    {
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate(null, "image/jpeg"));
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate([], "image/png"));
        Assert.Throws<ArgumentException>(() => FgDefectPhotos.Validate(new byte[FgDefectPhotos.MaxBytes + 1], "image/png"));
    }
}
