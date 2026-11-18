using System.Numerics;
using ImageMagick;

namespace Fishbowl.Media;

/// <summary>
/// A picture's fingerprint for near-duplicates (dHash): the picture shrunk
/// to 9×8 greys, one bit for each neighbour that is brighter than the next.
/// A copy at another size or quality, or the next frame of a burst, differs
/// in a few bits; another picture in about half of them.
/// </summary>
public static class PerceptualHash
{
    /// <summary>At most this many bits apart, two pictures taken close
    /// together look the same (a burst, a smaller copy).</summary>
    public const int SameWithin = 6;

    /// <summary>At most this many bits apart, two pictures look the same
    /// whenever they were taken — 64 bits say little about a picture, and a
    /// landscape shares its sky and horizon with many.</summary>
    public const int AlwaysSameWithin = 1;

    /// <summary>The fingerprint of an image file (a preview), or null when it can't be read.</summary>
    public static long? Of(string path)
    {
        try
        {
            using var image = new MagickImage(path);
            return Of(image);
        }
        catch (MagickException) { return null; }
        catch (IOException) { return null; }
    }

    public static long Of(MagickImage image)
    {
        using var small = (MagickImage)image.Clone();
        small.AutoOrient();
        small.ColorSpace = ColorSpace.Gray;
        small.Resize(new MagickGeometry(9, 8) { IgnoreAspectRatio = true });
        using var pixels = small.GetPixels();
        ulong bits = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var left = pixels.GetPixel(x, y).GetChannel(0);
                var right = pixels.GetPixel(x + 1, y).GetChannel(0);
                if (left > right) bits |= 1UL << bit;
                bit++;
            }
        }
        return unchecked((long)bits);
    }

    public static int Distance(long a, long b) => BitOperations.PopCount(unchecked((ulong)(a ^ b)));
}
