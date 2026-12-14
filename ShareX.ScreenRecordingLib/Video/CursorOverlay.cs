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
        if (handle == currentCursor) return true;
        nint copy = Desktop.CopyIcon(handle);
        if (copy == 0) return false;
        try
        {
            if (!Desktop.GetIconInfo(copy, out IconInfo info)) return false;
            try
            {
                bool monochrome = info.hbmColor == 0;
                Size original = WindowsImageInterop.GetBitmapSize(monochrome ? info.hbmMask : info.hbmColor);
                int height = monochrome ? original.Height / 2 : original.Height;
                double scale = options.CursorSizePercent / 100.0;
                Size size = new(ScaleDimension(original.Width, scale), ScaleDimension(height, scale));
                Point scaledHotspot = new(Math.Min(size.Width - 1, (int)Math.Round(info.xHotspot * scale)),
                    Math.Min(size.Height - 1, (int)Math.Round(info.yHotspot * scale)));

                using SKBitmap black = WindowsImageInterop.DrawIconBitmap(copy, size, SKColors.Black);
                using SKBitmap white = WindowsImageInterop.DrawIconBitmap(copy, size, SKColors.White);
                ReleaseSprite();
                blackView = Upload(black);
                whiteView = Upload(white);
                background = graphics.CreateTexture(size.Width, size.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource);
                backgroundView = graphics.Device.CreateShaderResourceView(background);
                cursorSize = size;
                hotspot = scaledHotspot;
                currentCursor = handle;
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
