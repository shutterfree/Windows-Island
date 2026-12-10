using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Island.Rendering;

/// <summary>
/// GPU-accelerated Liquid Glass ShaderEffect replicating the layered SVG glass filter pipeline:
/// blurred backdrop (sigma ~ 6.53) -> brighten & vibrance -> PNG/procedural displacement refraction (scale ~ 43)
/// -> subtle edge dispersion & glass readability tint.
/// </summary>
public sealed class LiquidGlassEffect : ShaderEffect
{
    private const string HlslSource = @"
sampler2D input : register(s0);
sampler2D dispMap : register(s1);

float2 SurfaceSize : register(c0);
float DisplacementScale : register(c1);
float BrightnessBoost : register(c2);
float SaturationBoost : register(c3);
float ChromaticStrength : register(c4);
float4 TintColor : register(c5);
float RefractionWeight : register(c6);

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 disp = tex2D(dispMap, uv);
    float2 offsetPx = (disp.rg - 0.5) * 2.0 * DisplacementScale * RefractionWeight;
    float2 safeSize = max(SurfaceSize, float2(32.0, 32.0));
    float2 uvOffset = offsetPx / safeSize;

    float2 uvR = saturate(uv + uvOffset * (1.0 + ChromaticStrength));
    float2 uvG = saturate(uv + uvOffset);
    float2 uvB = saturate(uv + uvOffset * (1.0 - ChromaticStrength));

    float3 col;
    col.r = tex2D(input, uvR).r;
    col.g = tex2D(input, uvG).g;
    col.b = tex2D(input, uvB).b;

    // Brighten + vibrance boost (mirrors SVG feComponentTransfer brighten stage)
    col *= BrightnessBoost;
    float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
    col = lerp(float3(luma, luma, luma), col, SaturationBoost);

    // Subtle glass tint + gentle rim caustic brightness from blue channel edge mask
    col += disp.b * 0.08;
    col = lerp(col, TintColor.rgb, TintColor.a);

    return float4(saturate(col), 1.0);
}
";

    private static readonly Lazy<PixelShader?> CompiledShader = new(CompilePixelShader);

    public static bool IsSupported => CompiledShader.Value != null;

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlassEffect), 0);

    public static readonly DependencyProperty DisplacementMapProperty =
        RegisterPixelShaderSamplerProperty("DisplacementMap", typeof(LiquidGlassEffect), 1);

    public static readonly DependencyProperty SurfaceSizeProperty =
        DependencyProperty.Register(nameof(SurfaceSize), typeof(Size), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(new Size(240, 36), PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty DisplacementScaleProperty =
        DependencyProperty.Register(nameof(DisplacementScale), typeof(double), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(43.0, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty BrightnessBoostProperty =
        DependencyProperty.Register(nameof(BrightnessBoost), typeof(double), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.12, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty SaturationBoostProperty =
        DependencyProperty.Register(nameof(SaturationBoost), typeof(double), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.18, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty ChromaticStrengthProperty =
        DependencyProperty.Register(nameof(ChromaticStrength), typeof(double), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.08, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty TintColorProperty =
        DependencyProperty.Register(nameof(TintColor), typeof(Color), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(Color.FromArgb(92, 12, 16, 24), PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty RefractionWeightProperty =
        DependencyProperty.Register(nameof(RefractionWeight), typeof(double), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(6)));

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Brush DisplacementMap
    {
        get => (Brush)GetValue(DisplacementMapProperty);
        set => SetValue(DisplacementMapProperty, value);
    }

    public Size SurfaceSize
    {
        get => (Size)GetValue(SurfaceSizeProperty);
        set => SetValue(SurfaceSizeProperty, value);
    }

    public double DisplacementScale
    {
        get => (double)GetValue(DisplacementScaleProperty);
        set => SetValue(DisplacementScaleProperty, value);
    }

    public double BrightnessBoost
    {
        get => (double)GetValue(BrightnessBoostProperty);
        set => SetValue(BrightnessBoostProperty, value);
    }

    public double SaturationBoost
    {
        get => (double)GetValue(SaturationBoostProperty);
        set => SetValue(SaturationBoostProperty, value);
    }

    public double ChromaticStrength
    {
        get => (double)GetValue(ChromaticStrengthProperty);
        set => SetValue(ChromaticStrengthProperty, value);
    }

    public Color TintColor
    {
        get => (Color)GetValue(TintColorProperty);
        set => SetValue(TintColorProperty, value);
    }

    public double RefractionWeight
    {
        get => (double)GetValue(RefractionWeightProperty);
        set => SetValue(RefractionWeightProperty, value);
    }

    public LiquidGlassEffect()
    {
        PixelShader = CompiledShader.Value;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(DisplacementMapProperty);
        UpdateShaderValue(SurfaceSizeProperty);
        UpdateShaderValue(DisplacementScaleProperty);
        UpdateShaderValue(BrightnessBoostProperty);
        UpdateShaderValue(SaturationBoostProperty);
        UpdateShaderValue(ChromaticStrengthProperty);
        UpdateShaderValue(TintColorProperty);
        UpdateShaderValue(RefractionWeightProperty);
    }

    public static LiquidGlassEffect? TryCreate(Brush displacementMap)
    {
        if (!IsSupported) return null;
        return new LiquidGlassEffect { DisplacementMap = displacementMap };
    }

    [DllImport("D3DCompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompile(
        [MarshalAs(UnmanagedType.LPStr)] string srcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? sourceName,
        IntPtr defines,
        IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out IntPtr codeBlob,
        out IntPtr errorBlob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSizeDelegate(IntPtr self);

    private static PixelShader? CompilePixelShader()
    {
        IntPtr codeBlob = IntPtr.Zero;
        IntPtr errorBlob = IntPtr.Zero;
        try
        {
            byte[] srcBytes = Encoding.ASCII.GetBytes(HlslSource);
            int hr = D3DCompile(
                HlslSource,
                (nuint)srcBytes.Length,
                "LiquidGlass.hlsl",
                IntPtr.Zero,
                IntPtr.Zero,
                "main",
                "ps_2_0",
                0x8000, // D3DCOMPILE_OPTIMIZATION_LEVEL3
                0,
                out codeBlob,
                out errorBlob);

            if (hr != 0 || codeBlob == IntPtr.Zero)
            {
                if (errorBlob != IntPtr.Zero)
                {
                    byte[] err = ReadBlob(errorBlob);
                    App.LogCrash("LiquidGlassShader", new InvalidOperationException(Encoding.UTF8.GetString(err)));
                }
                return null;
            }

            byte[] bytecode = ReadBlob(codeBlob);
            var shader = new PixelShader { ShaderRenderMode = ShaderRenderMode.Auto };
            shader.SetStreamSource(new MemoryStream(bytecode, writable: false));
            shader.Freeze();
            return shader;
        }
        catch (Exception ex)
        {
            App.LogCrash("LiquidGlassShader", ex);
            return null;
        }
        finally
        {
            ReleaseBlob(codeBlob);
            ReleaseBlob(errorBlob);
        }
    }

    private static byte[] ReadBlob(IntPtr blob)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size));
        IntPtr ptr = getPtr(blob);
        int size = (int)getSize(blob);
        byte[] data = new byte[size];
        Marshal.Copy(ptr, data, 0, size);
        return data;
    }

    private static void ReleaseBlob(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return;
        try
        {
            IntPtr vtable = Marshal.ReadIntPtr(blob);
            var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));
            release(blob);
        }
        catch { }
    }
}
