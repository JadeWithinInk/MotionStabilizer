using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using MotionStabilizer.Models;
using MotionStabilizer.Services;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using static MotionStabilizer.Overlay.DirectCompositionMotionRenderer;

namespace MotionStabilizer.Adaptive;

internal sealed class AdaptiveLayer : IDisposable
{
    internal const int Width = 640, Height = 360;
    private readonly AdaptiveTarget _target;
    private readonly MotionOverlayNativeWindow _window;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDCompositionDevice _composition = null!;
    private IDCompositionTarget _output = null!;
    private IDCompositionVisual _root = null!;
    private readonly Plane _shade = new();
    private readonly Plane _dots = new();
    private int _edgeWidth;
    private bool _visible;

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);

    private sealed class Plane : IDisposable
    {
        public IDCompositionVisual Visual = null!;
        public IDCompositionEffectGroup Effect = null!;
        public IDXGISwapChain1 Chain = null!;
        private float _alpha = -1;

        public bool SetAlpha(double value)
        {
            float alpha = (float)Math.Round(value, 3);
            if (_alpha == alpha) return false;
            Effect.SetOpacity(alpha).CheckError();
            _alpha = alpha;
            return true;
        }

        public void Dispose()
        {
            Visual?.Dispose();
            Effect?.Dispose();
            Chain?.Dispose();
        }
    }

    public AdaptiveLayer(AdaptiveTarget target)
    {
        _target = target;
        _window = new(target.X, target.Y, target.Width, target.Height);
        try
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out _device, out _, out _context).CheckError();
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            _composition = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgi);
            _composition.CreateTargetForHwnd(_window.Handle, true, out _output).CheckError();
            _composition.CreateVisual(out _root).CheckError();
            var scale = Matrix3x2.CreateScale((float)target.Width / Width, (float)target.Height / Height);
            _root.SetTransform(scale).CheckError();
            _output.SetRoot(_root).CheckError();
            CreatePlane(_shade);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreatePlane(Plane plane)
    {
        using var dxgi = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        plane.Chain = factory.CreateSwapChainForComposition(_device, new SwapChainDescription1
        {
            Width = Width, Height = Height, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput, BufferCount = 2,
            Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied
        }, null);
        _composition.CreateVisual(out plane.Visual).CheckError();
        _composition.CreateEffectGroup(out plane.Effect).CheckError();
        plane.Visual.SetEffect(plane.Effect).CheckError();
        plane.Visual.SetContent(plane.Chain).CheckError();
        _root.AddVisual(plane.Visual, true, null).CheckError();
    }

    internal static double Edge(double x, double y, double width)
    {
        double distance = Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y));
        double t = Math.Clamp(1 - distance / width, 0, 1);
        return t * t * (3 - 2 * t);
    }

    internal static void BuildShade(Span<uint> data, int edgeWidth)
    {
        double width = edgeWidth * 0.01;
        Span<uint> horizontal = stackalloc uint[Width];
        for (int x = 0; x < Width; x++)
            horizontal[x] = (uint)Math.Round(255 * Edge((x + 0.5) / Width, 0.5, width)) << 24;
        for (int y = 0; y < Height; y++)
        {
            var row = data.Slice(y * Width, Width);
            uint vertical = (uint)Math.Round(255 * Edge(0.5, (y + 0.5) / Height, width)) << 24;
            if (vertical == 0)
                horizontal.CopyTo(row);
            else
                for (int x = 0; x < Width; x++) row[x] = Math.Max(horizontal[x], vertical);
        }
    }

    private void BuildDots(Span<uint> data)
    {
        data.Clear();
        for (int y = 0; y < Height; y++)
        {
            double v = (y + 0.5) / Height;
            double dy = v - Math.Clamp(Math.Round(v * 4), 1, 3) / 4;
            if (Math.Abs(dy) * Height >= 1.7) continue;
            for (int x = 0; x < Width; x++)
            {
                double u = (x + 0.5) / Width;
                double dx = (Math.Min(u, 1 - u) - 0.022) * _target.Width / _target.Height;
                var a = (uint)Math.Round(255 * Math.Clamp(1.7 - Math.Sqrt(dx * dx + dy * dy) * Height, 0, 1));
                data[y * Width + x] = a * 0x01010101u;
            }
        }
    }

    private void Upload(Plane plane, int edgeWidth)
    {
        var buffer = ArrayPool<uint>.Shared.Rent(Width * Height);
        try
        {
            var data = buffer.AsSpan(0, Width * Height);
            if (edgeWidth != 0) BuildShade(data, edgeWidth);
            else BuildDots(data);
            using var surface = plane.Chain.GetBuffer<ID3D11Texture2D>(0);
            _context.UpdateSubresource<uint>(data, surface, 0, Width * 4);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(buffer);
        }
        plane.Chain.Present(0, PresentFlags.None).CheckError();
    }

    public void Update(OverlayConfig settings, double level)
    {
        if (level <= 0)
        {
            if (_visible) ShowWindow(_window.Handle, 0);
            _visible = false;
            return;
        }
        bool dirty = !_visible;
        if (_edgeWidth != settings.AdaptiveEdgeWidth)
        {
            _edgeWidth = settings.AdaptiveEdgeWidth;
            Upload(_shade, _edgeWidth);
            dirty = true;
        }
        dirty |= _shade.SetAlpha(level * settings.AdaptiveMaxOpacity / 100);
        double dots = settings.AdaptiveEdgeDots ? Math.Max(0, level - 0.6) * 0.75 : 0;
        if (dots > 0 && _dots.Visual == null)
        {
            CreatePlane(_dots);
            Upload(_dots, 0);
        }
        if (_dots.Visual != null) dirty |= _dots.SetAlpha(dots);
        if (dirty) _composition.Commit().CheckError();
        if (!_visible)
        {
            Win32Interop.SetWindowPos(_window.Handle, Win32Interop.HWND_TOPMOST, _target.X, _target.Y,
                _target.Width, _target.Height, Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_SHOWWINDOW);
            _visible = true;
        }
    }

    public void Dispose()
    {
        _output?.Dispose();
        _root?.Dispose();
        _dots.Dispose();
        _shade.Dispose();
        _composition?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _window.Dispose();
    }
}
