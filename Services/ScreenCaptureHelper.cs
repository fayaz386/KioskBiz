using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KioskBiz.Services
{
    public static class ScreenCaptureHelper
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hDC, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(
            IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
            IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;
        private const int DESKTOPVERTRES = 117;
        private const int DESKTOPHORZRES = 118;

        /// <summary>
        /// Captures the primary display as a resized JPEG byte array using Win32 GDI + WPF encoders (no extra NuGet packages).
        /// Safe to call from a background thread.
        /// </summary>
        public static byte[]? CaptureScreenJpeg(int maxWidth = 1280, int jpegQuality = 60)
        {
            IntPtr desktopHwnd = IntPtr.Zero;
            IntPtr hdcSrc = IntPtr.Zero;
            IntPtr hdcDest = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;

            try
            {
                desktopHwnd = GetDesktopWindow();
                hdcSrc = GetWindowDC(desktopHwnd);
                if (hdcSrc == IntPtr.Zero) return null;

                // Use physical desktop resolution so DPI scaling (125%/150%) does not crop the screen
                int width = GetDeviceCaps(hdcSrc, DESKTOPHORZRES);
                int height = GetDeviceCaps(hdcSrc, DESKTOPVERTRES);
                if (width <= 0 || height <= 0)
                {
                    width = (int)SystemParameters.PrimaryScreenWidth;
                    height = (int)SystemParameters.PrimaryScreenHeight;
                }
                if (width <= 0 || height <= 0) return null;

                hdcDest = CreateCompatibleDC(hdcSrc);
                hBitmap = CreateCompatibleBitmap(hdcSrc, width, height);
                if (hdcDest == IntPtr.Zero || hBitmap == IntPtr.Zero) return null;

                hOld = SelectObject(hdcDest, hBitmap);
                bool copied = BitBlt(hdcDest, 0, 0, width, height, hdcSrc, 0, 0, SRCCOPY | CAPTUREBLT);
                if (!copied) return null;

                BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                BitmapSource finalSource = source;
                if (maxWidth > 0 && width > maxWidth)
                {
                    double scale = (double)maxWidth / width;
                    finalSource = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                }

                if (finalSource.CanFreeze)
                {
                    finalSource.Freeze();
                }

                var encoder = new JpegBitmapEncoder
                {
                    QualityLevel = Math.Clamp(jpegQuality, 20, 95)
                };
                encoder.Frames.Add(BitmapFrame.Create(finalSource));

                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hOld != IntPtr.Zero && hdcDest != IntPtr.Zero) SelectObject(hdcDest, hOld);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (hdcDest != IntPtr.Zero) DeleteDC(hdcDest);
                if (hdcSrc != IntPtr.Zero) ReleaseDC(desktopHwnd, hdcSrc);
            }
        }
    }
}
