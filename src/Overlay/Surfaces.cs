using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

partial class Arc
{
    // ===================== Reusable DIB Surface =====================
    sealed class LayeredSurface : IDisposable
    {
        public IntPtr Hdc;
        public IntPtr HBitmap;
        public IntPtr OldBitmap;
        public IntPtr Bits;
        public Bitmap Bitmap;
        public Graphics Graphics;
        public int Width;
        public int Height;
        [DllImport("msvcrt.dll",CallingConvention=CallingConvention.Cdecl)]
        static extern IntPtr memset(IntPtr dest,int value,UIntPtr length);

        public void Ensure(int w, int h)
        {
            if (w < 1) w = 1;
            if (h < 1) h = 1;
            if (Width == w && Height == h && Hdc != IntPtr.Zero && Bitmap != null) return;
            Release();

            Hdc = CreateCompatibleDC(IntPtr.Zero);
            var bmi = new BITMAPINFOHEADER();
            bmi.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.biWidth = w;
            bmi.biHeight = -h; // top-down
            bmi.biPlanes = 1;
            bmi.biBitCount = 32;
            bmi.biCompression = 0;

            IntPtr bits;
            HBitmap = CreateDIBSection(Hdc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            if (HBitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                Release();
                throw new InvalidOperationException("CreateDIBSection failed");
            }
            Bits = bits;
            OldBitmap = SelectObject(Hdc, HBitmap);
            Bitmap = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, Bits);
            Graphics = Graphics.FromImage(Bitmap);
            Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Width = w;
            Height = h;

        }

        public void Clear()
        {
            if (Bits != IntPtr.Zero)
            {
                memset(Bits,0,(UIntPtr)checked((uint)(Width*Height*4)));
            }
        }

        public void CopyFrom(byte[] src)
        {
            if (Bits != IntPtr.Zero && src != null && src.Length == Width * Height * 4)
            {
                Marshal.Copy(src, 0, Bits, src.Length);
            }
        }

        public byte[] CaptureBytes()
        {
            if (Bits == IntPtr.Zero || Width <= 0 || Height <= 0) return null;
            var data = new byte[Width * Height * 4];
            Marshal.Copy(Bits, data, 0, data.Length);
            return data;
        }

        void Release()
        {
            if (Graphics != null) { Graphics.Dispose(); Graphics = null; }
            if (Bitmap != null) { Bitmap.Dispose(); Bitmap = null; }
            if (Hdc != IntPtr.Zero)
            {
                if (OldBitmap != IntPtr.Zero) SelectObject(Hdc, OldBitmap);
                OldBitmap = IntPtr.Zero;
                if (HBitmap != IntPtr.Zero) DeleteObject(HBitmap);
                HBitmap = IntPtr.Zero;
                DeleteDC(Hdc);
                Hdc = IntPtr.Zero;
            }
            Bits = IntPtr.Zero;
            Width = 0;
            Height = 0;

        }

        public void Dispose()
        {
            Release();
        }
    }

    sealed class OverlayPane : Form
    {
        readonly LayeredSurface surface = new LayeredSurface();
        public int Blend = BLEND_PREMUL_255;
        Rectangle lastBounds = Rectangle.Empty;

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var c = base.CreateParams;
                c.ExStyle |= OVERLAY_EXSTYLE;
                return c;
            }
        }

        public OverlayPane()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = false;
        }

        public void HideSafe()
        {
            if (Visible) Hide();
            lastBounds = Rectangle.Empty;
        }

        public bool Present(Rectangle bounds, Action<Graphics, LayeredSurface> drawAction)
        {
            if (bounds.IsEmpty || bounds.Width < 4 || bounds.Height < 4)
            {
                HideSafe();
                return false;
            }
            surface.Ensure(bounds.Width, bounds.Height);
            surface.Graphics.ResetClip();
            surface.Graphics.ResetTransform();
            surface.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            surface.Graphics.CompositingMode = CompositingMode.SourceOver;
            drawAction(surface.Graphics, surface);
            surface.Graphics.Flush();

            var pt = bounds.Location;
            var sz = bounds.Size;
            var zero = Point.Empty;
            int blend = Blend;
            bool ok = UpdateLayeredWindow(Handle, IntPtr.Zero, ref pt, ref sz, surface.Hdc, ref zero, 0, ref blend, ULW_ALPHA);
            if (ok)
            {
                if (!Visible) { Show(); stackDirty=true; }
                lastBounds = bounds;
            }
            return ok;
        }

        public bool RepositionOnly(Rectangle bounds)
        {
            if (surface.Hdc == IntPtr.Zero || bounds.Size != new Size(surface.Width, surface.Height)) return false;
            if (bounds == lastBounds && Visible) return true;
            var pt = bounds.Location;
            var sz = bounds.Size;
            var zero = Point.Empty;
            int blend = Blend;
            bool ok = UpdateLayeredWindow(Handle, IntPtr.Zero, ref pt, ref sz, surface.Hdc, ref zero, 0, ref blend, ULW_ALPHA);
            if (ok)
            {
                if (!Visible) { Show(); stackDirty=true; }
                lastBounds = bounds;
            }
            return ok;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) surface.Dispose();
            base.Dispose(disposing);
        }
    }
}
