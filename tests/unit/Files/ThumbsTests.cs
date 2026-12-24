using System.Security.Cryptography;

namespace SmrutiBase.Tests.Files;

/// <summary>
/// A thumb has the pixels PocketBase gives it on the same kind of CPU. Go joins a multiplication and the addition after
/// it into one step on ARM64 (rounded once) and never on x64 (rounded twice), so its own thumbs differ by a shade
/// between the two. The hashes are PocketBase 0.43.3's, from tests/probe/png-thumbs-probe.mjs on linux-arm64 and win-x64.
/// </summary>
public class ThumbsTests
{
    [Theory]
    [InlineData(100, 100, true, "84a9d4a39526")]
    [InlineData(100, 100, false, "7667e2a9dc1d")]
    [InlineData(0, 50, true, "2173843a486c")]
    [InlineData(0, 50, false, "77af456b807c")]
    [InlineData(50, 0, true, "b2faf3ad73dc")]
    [InlineData(50, 0, false, "b2faf3ad73dc")]
    public void Resized_gradient_has_PocketBases_pixels(int width, int height, bool fused, string hash)
    {
        // The probe's gradient: 64x48, opaque.
        var image = Thumbs.Image.New(64, 48);
        for (var y = 0; y < 48; y++)
            for (var x = 0; x < 64; x++)
                new byte[] { (byte)(x * 4), (byte)(y * 5), 128, 255 }.CopyTo(image.Pix, (y * 64 + x) * 4);

        var thumb = width > 0 && height > 0
            ? Thumbs.Fill(image, width, height, Thumbs.Anchor.Center, fused)
            : Thumbs.Resize(image, width, height, fused);

        Assert.Equal(hash, Convert.ToHexStringLower(SHA1.HashData(thumb.Pix))[..12]);
    }
}
