using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Moirce.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Moirce.Verification;

// Diagnostic only: GPU checks 64 interior pixels against each fixture color.
// The CPU receives two 8-byte occlusion counters, never image pixels.
internal sealed class GpuFixtureVerifier : IDisposable
{
    private readonly ID3D11DeviceContext context;
    private readonly ID3D11VertexShader vertex;
    private readonly ID3D11PixelShader blue, green;
    private readonly ID3D11Texture2D target;
    private readonly ID3D11RenderTargetView targetView;
    private readonly ID3D11Query query;

    internal GpuFixtureVerifier(ID3D11Device device, ID3D11DeviceContext context)
    {
        this.context = context;
        try
        {
            vertex = device.CreateVertexShader(CompileShader("vs_5_0", """
                float4 main(uint id : SV_VertexID) : SV_Position {
                    float2 p = id == 0 ? float2(-1,-1) : (id == 1 ? float2(-1,3) : float2(3,-1));
                    return float4(p,0,1);
                }
                """));
            const string pixel = """
                Texture2D<float4> source : register(t0);
                float4 main(float4 pos : SV_Position) : SV_Target {
                    uint w,h; source.GetDimensions(w,h);
                    int2 p = int2((pos.xy / 8.0 * 0.5 + 0.25) * float2(w,h));
                    float3 actual = source.Load(int3(p,0)).rgb;
                    if (any(abs(actual - EXPECTED / 255.0) > (1.5 / 255.0))) discard;
                    return float4(1,1,1,1);
                }
                """;
            blue = device.CreatePixelShader(CompileShader("ps_5_0", pixel.Replace("EXPECTED", "float3(0,0,139)")));
            green = device.CreatePixelShader(CompileShader("ps_5_0", pixel.Replace("EXPECTED", "float3(0,100,0)")));
            target = device.CreateTexture2D(new Texture2DDescription
            {
                Width = 8, Height = 8, MipLevels = 1, ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm, SampleDescription = new(1, 0),
                BindFlags = BindFlags.RenderTarget
            });
            targetView = device.CreateRenderTargetView(target);
            query = device.CreateQuery(QueryType.Occlusion);
        }
        catch { Dispose(); throw; }
    }

    internal static (ulong Blue, ulong Green) CheckFrame(GameFrame frame)
    {
        Marshal.AddRef(frame.Device); using var device = new ID3D11Device(frame.Device);
        Marshal.AddRef(frame.Texture); using var texture = new ID3D11Texture2D(frame.Texture);
        using var context = device.ImmediateContext;
        using var view = device.CreateShaderResourceView(texture);
        using var verifier = new GpuFixtureVerifier(device, context);
        return verifier.Check(view);
    }

    internal static void AssertBlue(GameFrame frame, string? message = null)
    {
        var counts = CheckFrame(frame);
        if (counts.Blue != 64 || counts.Green != 0)
            throw new IOException(message ?? $"Unexpected GPU display pixels: {counts}.");
    }

    internal (ulong Blue, ulong Green) Check(ID3D11ShaderResourceView sourceView)
    {
        context.RSSetViewport(new Viewport(0, 0, 8, 8));
        context.OMSetRenderTargets(targetView);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(vertex);
        context.PSSetShaderResource(0, sourceView);
        try { return (Count(blue), Count(green)); }
        finally { context.PSSetShaderResource(0, null!); }
    }

    private unsafe ulong Count(ID3D11PixelShader shader)
    {
        context.PSSetShader(shader);
        context.Begin(query);
        context.Draw(3, 0);
        GpuSync.WaitForQuery(context, query, static () => "GPU color verification did not complete.", timeoutMs: 500);
        ulong count = 0;
        context.GetData(query, (nint)(&count), sizeof(ulong), AsyncGetDataFlags.None).CheckError();
        return count;
    }

    private static byte[] CompileShader(string profile, string source)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(source);
        nint code = 0, errors = 0;
        try
        {
            int hr = D3DCompile(bytes, (nuint)bytes.Length, null, 0, 0, "main", profile, 0x8000, 0, out code, out errors);
            if (hr < 0)
            {
                if (errors == 0) throw new InvalidOperationException($"Shader compilation failed: 0x{hr:X8}");
                var pointer = Marshal.GetDelegateForFunctionPointer<BlobPointer>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(errors), 3 * IntPtr.Size));
                throw new InvalidOperationException(Marshal.PtrToStringAnsi(pointer(errors)));
            }
            var data = Marshal.GetDelegateForFunctionPointer<BlobPointer>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(code), 3 * IntPtr.Size))(code);
            var size = (int)Marshal.GetDelegateForFunctionPointer<BlobSize>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(code), 4 * IntPtr.Size))(code);
            byte[] result = new byte[size];
            Marshal.Copy(data, result, 0, size);
            return result;
        }
        finally
        {
            if (code != 0) Marshal.Release(code);
            if (errors != 0) Marshal.Release(errors);
        }
    }

    public void Dispose()
    {
        query?.Dispose();
        targetView?.Dispose();
        target?.Dispose();
        green?.Dispose();
        blue?.Dispose();
        vertex?.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nint BlobPointer(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nuint BlobSize(nint self);
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] source, nuint length, string? name, nint defines, nint include,
        string entry, string target, uint flags, uint flags2, out nint code, out nint errors);
}
