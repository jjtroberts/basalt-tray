using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace BasaltTray;

/// <summary>Basalt's favicon with a status dot in the corner; grey with no dot while stopped.</summary>
sealed class StatusIcons : IDisposable
{
    readonly Bitmap? mark;
    readonly Dictionary<State, (Icon Icon, IntPtr Handle)> made = [];

    public StatusIcons(string faviconPath)
    {
        if (File.Exists(faviconPath))
        {
            using var loaded = new Bitmap(faviconPath);
            mark = new Bitmap(loaded);                              // a copy: the file stays unlocked
        }
    }

    public Icon For(State state)
    {
        if (!made.TryGetValue(state, out var entry))
        {
            entry = Make(state);
            made[state] = entry;
        }
        return entry.Icon;
    }

    static Color? DotColor(State s) => s switch
    {
        State.Ready => Color.FromArgb(46, 204, 113),
        State.Starting or State.Loading or State.Stopping => Color.FromArgb(243, 156, 18),
        State.Idle or State.Foreign => Color.FromArgb(52, 152, 219),
        State.Failed => Color.FromArgb(231, 76, 60),
        _ => null,
    };

    (Icon, IntPtr) Make(State state)
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            bool grey = state is State.Stopped or State.Unknown;
            if (mark != null)
            {
                using var attrs = new ImageAttributes();
                if (grey)
                {
                    attrs.SetColorMatrix(new ColorMatrix([
                        [0.30f, 0.30f, 0.30f, 0, 0],
                        [0.59f, 0.59f, 0.59f, 0, 0],
                        [0.11f, 0.11f, 0.11f, 0, 0],
                        [0, 0, 0, 0.75f, 0],
                        [0, 0, 0, 0, 1],
                    ]));
                }
                g.DrawImage(mark, new Rectangle(0, 0, 32, 32), 0, 0, mark.Width, mark.Height, GraphicsUnit.Pixel, attrs);
            }
            else
            {
                using var body = new SolidBrush(grey ? Color.Gray : Color.FromArgb(70, 70, 70));
                g.FillEllipse(body, 2, 2, 28, 28);
            }
            if (DotColor(state) is Color c)
            {
                using var ring = new SolidBrush(Color.FromArgb(24, 24, 24));
                using var fill = new SolidBrush(c);
                g.FillEllipse(ring, 15, 15, 17, 17);
                g.FillEllipse(fill, 17, 17, 13, 13);
            }
        }
        IntPtr handle = bmp.GetHicon();
        return (Icon.FromHandle(handle), handle);
    }

    public void Dispose()
    {
        foreach (var (icon, handle) in made.Values)
        {
            icon.Dispose();
            Native.DestroyIcon(handle);
        }
        made.Clear();
        mark?.Dispose();
    }
}
