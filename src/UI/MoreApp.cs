using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Encore.UI;

/// <summary>My other apps, shown at the bottom of the settings.</summary>
sealed record MoreApp(string Name, string About, string Page, string Picture)
{
    public static readonly MoreApp[] All =
    [
        new("LightningTune", "PC cleaner and tune-up", "https://github.com/ItsTHNDR/LightningTune", "more.lightningtune.png"),
        new("GSP", "Game server and region picker", "https://github.com/ItsTHNDR/GSP", "more.gsp.png"),
    ];

    Bitmap? icon;

    /// <summary>Its icon at this size. Kept, so it's only scaled once.</summary>
    public Bitmap Icon(int size)
    {
        if (icon?.Width == size) return icon;
        icon?.Dispose();
        using var s = typeof(MoreApp).Assembly.GetManifestResourceStream(Picture)!;
        using var full = new Bitmap(s);
        icon = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(icon);
        using var ia = new ImageAttributes();
        ia.SetWrapMode(WrapMode.TileFlipXY);   // no see-through line at the edges
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(full, new Rectangle(0, 0, size, size), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel, ia);
        return icon;
    }
}
