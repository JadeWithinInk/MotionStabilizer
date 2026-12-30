using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using MapFlags = Vortice.Direct3D11.MapFlags;
using ResultCode = Vortice.DXGI.ResultCode;

namespace MotionStabilizer.Adaptive;

internal sealed class DesktopSampler : IDisposable
{
    private const int Width = MotionEstimator.Width;
    private const int Height = MotionEstimator.Height;
    private static readonly Lazy<byte[]> SdrShader = new(() => Compile(false));
    private static readonly Lazy<byte[]> HdrShader = new(() => Compile(true));

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private ID3D11DeviceContext3? _context3;
    private AutoResetEvent? _completed;
    private long _submittedAt;
    public long SampleTime { get; private set; }
    private IDXGIOutputDuplication _duplication = null!;
    private ID3D11Texture2D _packed = null!;
    private ID3D11Texture2D _staging = null!;
    private ID3D11Texture2D? _copy;
    private ID3D11ShaderResourceView? _copyView;
    private Format _format;
    private bool _ownsFrame;
    private bool _pending;
    private bool _disposed;

    public DesktopSampler(IntPtr monitor)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint i = 0; adapter.EnumOutputs(i, out var output).Success; i++)
                    {
                        using (output)
                        {
                            if (output.Description.Monitor != monitor) continue;
                            Initialize(adapter, output);
                            return;
                        }
                    }
                }
            }
            throw new InvalidOperationException("The selected display is unavailable.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Initialize(IDXGIAdapter adapter, IDXGIOutput output)
    {
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out _device, out _, out _context).CheckError();
        _context3 = _context.QueryInterfaceOrNull<ID3D11DeviceContext3>();
        if (_context3 != null) _completed = new AutoResetEvent(false);
        using var modern = output.QueryInterfaceOrNull<IDXGIOutput5>();
        if (modern != null)
        {
            Format[] formats = [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm];
            _duplication = modern.DuplicateOutput1(_device, formats);
        }
        else
        {
            using var legacy = output.QueryInterface<IDXGIOutput1>();
            _duplication = legacy.DuplicateOutput(_device);
        }

        _packed = _device.CreateTexture2D(Format.R32_UInt, Width / 4, Height, bindFlags: BindFlags.UnorderedAccess);
        _staging = _device.CreateTexture2D(Format.R32_UInt, Width / 4, Height, bindFlags: BindFlags.None,
            usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
        using var target = _device.CreateUnorderedAccessView(_packed);
        using var sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
        _context.CSSetUnorderedAccessView(0, target);
        _context.CSSetSampler(0, sampler);
    }

    public bool TrySample(Span<byte> luma)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (luma.Length < Width * Height) throw new ArgumentException("Luma buffer is too small.", nameof(luma));
        bool ready = _pending && TryRead(luma);
        if (_pending) return false;

        if (_ownsFrame)
        {
            _ownsFrame = false;
            _duplication.ReleaseFrame().CheckError();
        }
        var result = _duplication.AcquireNextFrame(0, out var info, out var resource);
        if (result == ResultCode.WaitTimeout) return ready;
        result.CheckError();
        _ownsFrame = true;
        using (resource)
        {
            if (info.LastPresentTime == 0) return ready;
            using var frame = resource.QueryInterface<ID3D11Texture2D>();
            Submit(frame);
        }
        return ReadLatest(luma) || ready;
    }

    private bool ReadLatest(Span<byte> luma)
    {
        if (_completed == null)
            Thread.Sleep(4);
        else if (!_completed.WaitOne(4))
            return TryRead(luma);
        // Some drivers report WasStillDrawing on the first nonblocking map even after completion.
        return TryRead(luma) || TryRead(luma);
    }

    private void Submit(ID3D11Texture2D frame)
    {
        _submittedAt = Stopwatch.GetTimestamp();
        var desc = frame.Description;
        if (_format != desc.Format)
        {
            bool hdr = desc.Format == Format.R16G16B16A16_Float;
            using var shader = _device.CreateComputeShader((hdr ? HdrShader : SdrShader).Value);
            _context.CSSetShader(shader);
            _format = desc.Format;
        }
        using var direct = (desc.BindFlags & BindFlags.ShaderResource) != 0
            ? _device.CreateShaderResourceView(frame) : null;
        if (direct == null)
        {
            var cached = _copy?.Description ?? default;
            if (_copy == null || cached.Format != desc.Format ||
                cached.Width != desc.Width || cached.Height != desc.Height)
            {
                _copyView?.Dispose();
                _copy?.Dispose();
                _copy = _device.CreateTexture2D(desc.Format, desc.Width, desc.Height);
                _copyView = _device.CreateShaderResourceView(_copy);
            }
            _context.CopyResource(_copy, frame);
        }
        _context.CSSetShaderResource(0, direct ?? _copyView);
        _context.Dispatch(Width / 32, Height / 10, 1);
        _context.CSSetShaderResource(0, null);
        _context.CopyResource(_staging, _packed);
        if (_context3 != null && _completed != null)
        {
            _completed.Reset();
            _context3.Flush1(ContextType.All, _completed.SafeWaitHandle.DangerousGetHandle());
        }
        else _context.Flush();
        _pending = true;
    }

    private bool TryRead(Span<byte> luma)
    {
        var result = _context.Map(_staging, 0, MapMode.Read, MapFlags.DoNotWait, out var data);
        if (result == ResultCode.WasStillDrawing) return false;
        result.CheckError();
        try
        {
            int pitch = checked((int)data.RowPitch);
            var bytes = data.AsSpan(pitch * Height);
            if (pitch == Width)
                bytes.CopyTo(luma);
            else
                for (int y = 0; y < Height; y++)
                    bytes.Slice(y * pitch, Width).CopyTo(luma.Slice(y * Width, Width));
            SampleTime = _submittedAt;
            _pending = false;
            return true;
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsFrame) _duplication.ReleaseFrame();
        _duplication?.Dispose();
        _context?.ClearState();
        _copyView?.Dispose();
        _copy?.Dispose();
        _staging?.Dispose();
        _packed?.Dispose();
        _context3?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _completed?.Dispose();
    }

    private static byte[] Compile(bool hdr)
    {
        string hlsl = $$"""
            Texture2D<float4> screen : register(t0);
            SamplerState bilinear : register(s0);
            RWTexture2D<uint> outputLuma : register(u0);

            [numthreads(8, 10, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                uint packed = 0;
                [loop] for (uint i = 0; i < 4; ++i)
                {
                    float2 pixel = float2(id.x * 4 + i, id.y);
                    float3 rgb = 0;
                    [unroll] for (int y = 0; y < 4; ++y)
                    [unroll] for (int x = 0; x < 4; ++x)
                    {
                        float2 uv = (pixel + (float2(x, y) + 0.5) * 0.25) / float2({{Width}}, {{Height}});
                        rgb += screen.SampleLevel(bilinear, uv, 0).rgb;
                    }
                    float l = max(0, dot(rgb, float3(0.2126, 0.7152, 0.0722)) / 16);
                    {{(hdr ? "l = sqrt(l / (1 + l));" : "")}}
                    packed |= ((uint)round(saturate(l) * 255)) << (8 * i);
                }
                outputLuma[id.xy] = packed;
            }
            """;
        int hr = D3DCompile(hlsl, (nuint)hlsl.Length, 0, 0, 0, "main", "cs_5_0", 0, 0, out var code, out var errors);
        using var diagnostics = errors == 0 ? null : new Blob(errors);
        using var shader = code == 0 ? null : new Blob(code);
        if (hr < 0 || shader == null)
            throw new InvalidOperationException(diagnostics?.AsString() ?? $"Shader compilation failed (0x{hr:X8}).");
        return shader.AsBytes();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(string source, nuint size, nint name,
        nint defines, nint include, string entry, string target, uint flags1, uint flags2,
        out nint code, out nint errors);
}
