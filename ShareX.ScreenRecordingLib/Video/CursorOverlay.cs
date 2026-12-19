#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib;
using SkiaSharp;
using System.Drawing;
using System.IO;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Box = Vortice.Mathematics.Box;
using Viewport = Vortice.Mathematics.Viewport;
using Desktop = ShareX.HelpersLib.NativeMethods;
using NativeMethods = ShareX.ScreenRecordingLib.Native.NativeMethods;

namespace ShareX.ScreenRecordingLib.Video;

internal sealed unsafe class CursorOverlay : IDisposable
{
    private const string Source = """
        Texture2D<float4> blackCursor : register(t0);
        Texture2D<float4> whiteCursor : register(t1);
        Texture2D<float4> background : register(t2);

        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD0; };

        Vertex VS(uint id : SV_VertexID)
        {
            Vertex output;
            output.uv = float2((id << 1) & 2, id & 2);
            output.position = float4(output.uv.x * 2 - 1, 1 - output.uv.y * 2, 0, 1);
            return output;
        }

        float4 PS(Vertex input) : SV_Target
        {
            uint width, height;
            background.GetDimensions(width, height);
            int3 pixel = int3(input.uv * float2(width, height), 0);
            float3 black = blackCursor.Load(pixel).rgb;
            float3 white = whiteCursor.Load(pixel).rgb;
            // Black and white renders retain transparency and monochrome XOR pixels.
            return float4(black + background.Load(pixel).rgb * (white - black), 1);
        }
        """;

    private static readonly Lazy<byte[]> vertexCode = new(() => ShaderCompiler.Compile(Source, "recording cursor", "VS", "vs_5_0"));
    private static readonly Lazy<byte[]> pixelCode = new(() => ShaderCompiler.Compile(Source, "recording cursor", "PS", "ps_5_0"));
    private readonly GraphicsDevice graphics;
    private readonly GpuVideoProcessor processor;
    private readonly RecordingOptions options;
    private readonly Size windowSize;
    private readonly nint presetCursor;
    private ID3D11Multithread multithread = null!;
    private ID3D11VertexShader vertexShader = null!;
    private ID3D11PixelShader pixelShader = null!;
    private ID3D11RasterizerState rasterizer = null!;
    private ID3D11Texture2D? background;
    private ID3D11ShaderResourceView? blackView, whiteView, backgroundView;
    private nint currentCursor;
    private string? currentImagePath;
    private Size cursorSize;
    private Point hotspot;
    private Rectangle restoreArea;
    private Box restoreBox;

    public CursorOverlay(GraphicsDevice graphics, GpuVideoProcessor processor, RecordingOptions options, Size windowSize)
    {
        this.graphics = graphics;
        this.processor = processor;
        this.options = options;
        this.windowSize = windowSize;
        // These are shared system handles. Leave their lifetime to Windows.
        presetCursor = options.CursorShape switch
        {
            RecordingCursorShape.Arrow => Desktop.LoadCursor(0, 32512),
            RecordingCursorShape.Crosshair => Desktop.LoadCursor(0, 32515),
            RecordingCursorShape.Hand => Desktop.LoadCursor(0, 32649),
            _ => 0
        };
        try
        {
            multithread = graphics.Context.QueryInterface<ID3D11Multithread>();
            vertexShader = graphics.Device.CreateVertexShader(vertexCode.Value);
            pixelShader = graphics.Device.CreatePixelShader(pixelCode.Value);
            rasterizer = graphics.Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
        }
        catch { Dispose(); throw; }
    }

    public void Draw(Point regionOrigin)
    {
        CursorInfo info = new() { cbSize = sizeof(CursorInfo) };
        if (!Desktop.GetCursorInfo(out info) || (info.flags & NativeConstants.CURSOR_SHOWING) == 0) return;

        if (options.WindowHandle != 0 && !TryGetWindowOrigin(info.ptScreenPos, out regionOrigin)) return;
        nint handle = presetCursor != 0 ? presetCursor : info.hCursor;
        if (!UpdateSprite(handle)) return;

        Rectangle bounds = new(info.ptScreenPos.X - regionOrigin.X - hotspot.X,
            info.ptScreenPos.Y - regionOrigin.Y - hotspot.Y, cursorSize.Width, cursorSize.Height);
        Rectangle visible = Rectangle.Intersect(bounds, new Rectangle(0, 0, processor.Width, processor.Height));
        if (visible.Width <= 0 || visible.Height <= 0) return;

        int left = visible.X - bounds.X;
        int top = visible.Y - bounds.Y;
        ID3D11DeviceContext context = graphics.Context;
        multithread.Enter();
        try
        {
            // Save only the pixels touched by the cursor. The capture canvas persists across output frames.
            context.CopySubresourceRegion(background!, 0, (uint)left, (uint)top, 0, processor.Canvas, 0,
                new Box(visible.Left, visible.Top, 0, visible.Right, visible.Bottom, 1));
            restoreArea = visible;
            restoreBox = new Box(left, top, 0, left + visible.Width, top + visible.Height, 1);

            context.IASetInputLayout(null);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.VSSetShader(vertexShader);
            context.PSSetShader(pixelShader);
            context.RSSetState(rasterizer);
            context.RSSetViewport(new Viewport(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            context.OMSetBlendState(null);
            context.OMSetRenderTargets(processor.CanvasView);
            context.PSSetShaderResource(0, blackView!);
            context.PSSetShaderResource(1, whiteView!);
            context.PSSetShaderResource(2, backgroundView!);
            context.Draw(3, 0);
        }
        finally
        {
            try
            {
                context.PSSetShaderResource(0, null!);
                context.PSSetShaderResource(1, null!);
                context.PSSetShaderResource(2, null!);
                context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            }
            finally { multithread.Leave(); }
        }
    }

    public void Restore()
    {
        if (restoreArea.IsEmpty) return;
        graphics.Context.CopySubresourceRegion(processor.Canvas, 0, (uint)restoreArea.X, (uint)restoreArea.Y, 0, background!, 0, restoreBox);
        restoreArea = Rectangle.Empty;
    }

    private bool TryGetWindowOrigin(Point pointer, out Point origin)
    {
        origin = Point.Empty;
        nint window = options.WindowHandle;
        nint pointedWindow = NativeMethods.WindowFromPhysicalPoint(pointer);
        if (pointedWindow != window && !NativeMethods.IsChild(window, pointedWindow)) return false;

        // WGC normally uses the DWM frame; some windows include the outer resize border.
        bool hasFrame = Desktop.GetExtendedFrameBounds(window, out Rectangle frame);
        if (hasFrame && frame.Size == windowSize)
        {
            origin = frame.Location;
            return true;
        }

        Rectangle outer = Desktop.GetWindowRect(window);
        origin = outer.Size == windowSize || !hasFrame ? outer.Location : frame.Location;
        return hasFrame || !outer.IsEmpty;
    }

    private bool UpdateSprite(nint handle)
    {
        if (handle == 0) return false;
        string? customPath = GetCustomCursorImagePath(handle);
        if (backgroundView != null && handle == currentCursor && string.Equals(customPath, currentImagePath, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath) && TryUpdateCustomSprite(customPath))
        {
            currentCursor = handle;
            currentImagePath = customPath;
            return true;
        }

        nint copy = Desktop.CopyIcon(handle);
        if (copy == 0) return false;
        try
        {
            if (!Desktop.GetIconInfo(copy, out IconInfo info)) return false;
            try
            {
                bool monochrome = info.hbmColor == 0;
                Size bitmapSize = WindowsImageInterop.GetBitmapSize(monochrome ? info.hbmMask : info.hbmColor);
                Size original = new(bitmapSize.Width, monochrome ? bitmapSize.Height / 2 : bitmapSize.Height);
                double scale = options.CursorSizePercent / 100.0;
                Size size = new(ScaleDimension(original.Width, scale), ScaleDimension(original.Height, scale));
                Point scaledHotspot = new(Math.Min(size.Width - 1, (int)Math.Round(info.xHotspot * scale)),
                    Math.Min(size.Height - 1, (int)Math.Round(info.yHotspot * scale)));

                // Rasterize at the cursor's native resolution, then use a cubic resampler
                // for the final size. Scaling the GDI cursor directly produces jagged edges.
                using SKBitmap blackSource = WindowsImageInterop.DrawIconBitmap(copy, original, SKColors.Black);
                using SKBitmap whiteSource = WindowsImageInterop.DrawIconBitmap(copy, original, SKColors.White);
                using SKBitmap black = RenderCursor(blackSource, size, SKColors.Black);
                using SKBitmap white = RenderCursor(whiteSource, size, SKColors.White);
                ReleaseSprite();
                blackView = Upload(black);
                whiteView = Upload(white);
                background = graphics.CreateTexture(size.Width, size.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource);
                backgroundView = graphics.Device.CreateShaderResourceView(background);
                cursorSize = size;
                hotspot = scaledHotspot;
                currentCursor = handle;
                currentImagePath = customPath;
                return true;
            }
            finally
            {
                if (info.hbmColor != 0) Desktop.DeleteObject(info.hbmColor);
                if (info.hbmMask != 0) Desktop.DeleteObject(info.hbmMask);
            }
        }
        finally { Desktop.DestroyIcon(copy); }
    }

    private string? GetCustomCursorImagePath(nint handle)
    {
        if (MatchesSystemCursor(handle, 32512)) return options.CursorArrowImagePath; // IDC_ARROW
        if (MatchesSystemCursor(handle, 32649)) return options.CursorHandImagePath; // IDC_HAND
        if (MatchesSystemCursor(handle, 32513)) return options.CursorTextImagePath; // IDC_IBEAM
        if (MatchesSystemCursor(handle, 32514) || MatchesSystemCursor(handle, 32650)) return options.CursorWaitImagePath; // IDC_WAIT / IDC_APPSTARTING
        if (MatchesSystemCursor(handle, 32515)) return options.CursorCrosshairImagePath; // IDC_CROSS
        if (MatchesSystemCursor(handle, 32642) || MatchesSystemCursor(handle, 32643) ||
            MatchesSystemCursor(handle, 32644) || MatchesSystemCursor(handle, 32645))
            return options.CursorResizeImagePath; // diagonal / horizontal / vertical resize
        if (MatchesSystemCursor(handle, 32646)) return options.CursorMoveImagePath; // IDC_SIZEALL
        if (MatchesSystemCursor(handle, 32648)) return options.CursorNotAllowedImagePath; // IDC_NO
        return options.CursorOtherImagePath;
    }

    private static bool MatchesSystemCursor(nint handle, int resourceId) =>
        handle == Desktop.LoadCursor(0, resourceId);

    private bool TryUpdateCustomSprite(string path)
    {
        try
        {
            using SKBitmap? source = SKBitmap.Decode(path);
            if (source == null || source.Width is < 1 or > 512 || source.Height is < 1 or > 512)
                return false;

            double scale = options.CursorSizePercent / 100.0;
            Size size = new(ScaleDimension(source.Width, scale), ScaleDimension(source.Height, scale));
            using SKBitmap black = RenderCursor(source, size, SKColors.Black);
            using SKBitmap white = RenderCursor(source, size, SKColors.White);
            ReleaseSprite();
            blackView = Upload(black);
            whiteView = Upload(white);
            background = graphics.CreateTexture(size.Width, size.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource);
            backgroundView = graphics.Device.CreateShaderResourceView(background);
            cursorSize = size;
            // PNG/WebP images use their top-left corner as the pointer hotspot.
            hotspot = Point.Empty;
            return true;
        }
        catch
        {
            ReleaseSprite();
            return false;
        }
    }

    private static SKBitmap RenderCursor(SKBitmap source, Size size, SKColor background)
    {
        SKBitmap result = new(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        try
        {
            using SKCanvas canvas = new(result);
            canvas.Clear(background);
            using SKImage image = SKImage.FromBitmap(source);
            canvas.DrawImage(image, new SKRect(0, 0, size.Width, size.Height),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
            canvas.Flush();
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static int ScaleDimension(int pixels, double scale) => Math.Max(1, (int)Math.Round(pixels * scale));

    private ID3D11ShaderResourceView Upload(SKBitmap bitmap)
    {
        using ID3D11Texture2D texture = graphics.CreateTexture(bitmap.Width, bitmap.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource);
        graphics.Context.UpdateSubresource(texture, 0, null, bitmap.GetPixels(), (uint)bitmap.RowBytes, 0);
        return graphics.Device.CreateShaderResourceView(texture);
    }

    private void ReleaseSprite()
    {
        blackView?.Dispose();
        whiteView?.Dispose();
        backgroundView?.Dispose();
        background?.Dispose();
        blackView = whiteView = backgroundView = null;
        background = null;
    }

    public void Dispose()
    {
        ReleaseSprite();
        rasterizer?.Dispose();
        pixelShader?.Dispose();
        vertexShader?.Dispose();
        multithread?.Dispose();
    }
}
