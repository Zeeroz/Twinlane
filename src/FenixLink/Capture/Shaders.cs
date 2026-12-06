namespace FenixLink.Capture;

/// <summary>
/// Shaders HLSL compilés à l'exécution : mise à l'échelle (filtre boîte 4 taps),
/// incrustation du curseur et conversion RGB → UYVY BT.709 (plage limitée),
/// le format natif de NDI. Tout se fait sur le GPU, le CPU ne fait que transmettre.
/// </summary>
internal static class Shaders
{
    public const string Source = @"
cbuffer Params : register(b0)
{
    float4 outSize;   // largeur, hauteur, 1/largeur, 1/hauteur (en pixels de sortie)
    float4 curRect;   // x, y, largeur, hauteur du curseur (pixels source)
    float4 srcInfo;   // largeur source, hauteur source, curseur visible, filtre 4 taps
};

Texture2D    srcTex : register(t0);
Texture2D    curTex : register(t1);
SamplerState smp    : register(s0);

float4 VS(uint id : SV_VertexID) : SV_POSITION
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

float3 Fetch(float2 uv)
{
    float3 c;
    if (srcInfo.w > 0.5)
    {
        float2 d = 0.25 * outSize.zw;
        c = (srcTex.SampleLevel(smp, uv + float2(-d.x, -d.y), 0).rgb +
             srcTex.SampleLevel(smp, uv + float2( d.x, -d.y), 0).rgb +
             srcTex.SampleLevel(smp, uv + float2(-d.x,  d.y), 0).rgb +
             srcTex.SampleLevel(smp, uv + float2( d.x,  d.y), 0).rgb) * 0.25;
    }
    else
    {
        c = srcTex.SampleLevel(smp, uv, 0).rgb;
    }

    if (srcInfo.z > 0.5)
    {
        float2 cp = uv * srcInfo.xy - curRect.xy;
        if (cp.x >= 0 && cp.y >= 0 && cp.x < curRect.z && cp.y < curRect.w)
        {
            float4 k = curTex.Load(int3(int2(cp), 0));
            if (k.a < 0.002 && k.r > 0.5) c = 1.0 - c;      // pixel inversé (curseur XOR)
            else c = lerp(c, k.rgb, k.a);
        }
    }
    return saturate(c);
}

static const float3 Luma709 = float3(0.2126, 0.7152, 0.0722);

// Une texel RGBA8 de sortie = 2 pixels UYVY : R=U, G=Y0, B=V, A=Y1
float4 PS(float4 pos : SV_POSITION) : SV_TARGET
{
    float x0 = (floor(pos.x) * 2.0 + 0.5) * outSize.z;
    float y  = pos.y * outSize.w;
    float3 a = Fetch(float2(x0, y));
    float3 b = Fetch(float2(x0 + outSize.z, y));

    float ya = dot(a, Luma709);
    float yb = dot(b, Luma709);
    float3 m = (a + b) * 0.5;
    float ym = dot(m, Luma709);
    float cb = (m.b - ym) / 1.8556;
    float cr = (m.r - ym) / 1.5748;

    const float ys = 219.0 / 255.0, yo = 16.0 / 255.0;
    const float cs = 224.0 / 255.0, co = 128.0 / 255.0;
    return float4(co + cb * cs, yo + ya * ys, co + cr * cs, yo + yb * ys);
}
";
}
