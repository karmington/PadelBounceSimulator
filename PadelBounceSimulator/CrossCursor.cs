using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PadelBounceSimulator;

/// <summary>
/// A thin white crosshair cursor with partial opacity (the system <see cref="Cursors.Cross"/> can't be made
/// transparent). Built from a 32-bit ARGB bitmap so the per-pixel alpha is kept.
/// </summary>
public sealed class CrossCursor : IDisposable
{
    private readonly IntPtr handle;

    public Cursor Cursor { get; }

    /// <param name="opacity">0 = invisible, 1 = solid.</param>
    public CrossCursor(float opacity)
    {
        Size size = SystemInformation.CursorSize; // 32 px at 100% scaling, larger on high-DPI screens
        int n = size.Width;
        int c = n / 2;
        float scale = n / 32f;
        int halfLength = (int)MathF.Round(10f * scale); // arm length, like the system cross
        int width = Math.Max(1, (int)MathF.Round(scale));

        using var bitmap = new Bitmap(n, n, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(Color.FromArgb((int)MathF.Round(255f * Math.Clamp(opacity, 0f, 1f)), Color.White)))
        {
            g.Clear(Color.Transparent);
            g.FillRectangle(brush, c - halfLength, c - width / 2, 2 * halfLength + 1, width); // horizontal
            g.FillRectangle(brush, c - width / 2, c - halfLength, width, 2 * halfLength + 1); // vertical
        }

        // GetHicon gives an icon; turn it into a cursor with the hotspot at the centre of the cross.
        IntPtr icon = bitmap.GetHicon();
        try
        {
            if (!GetIconInfo(icon, out IconInfo info))
            {
                throw new InvalidOperationException("GetIconInfo failed.");
            }
            try
            {
                info.IsIcon = false;
                info.HotspotX = c;
                info.HotspotY = c;
                handle = CreateIconIndirect(ref info);
                if (handle == IntPtr.Zero)
                {
                    throw new InvalidOperationException("CreateIconIndirect failed.");
                }
            }
            finally
            {
                DeleteObject(info.MaskBitmap);
                DeleteObject(info.ColorBitmap);
            }
        }
        finally
        {
            DestroyIcon(icon);
        }
        Cursor = new Cursor(handle); // doesn't take ownership of the handle: destroyed in Dispose
    }

    public void Dispose()
    {
        Cursor.Dispose();
        DestroyIcon(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
