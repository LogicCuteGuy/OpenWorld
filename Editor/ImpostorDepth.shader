// Editor-only replacement shader for ImpostorBaker: writes normalized eye depth
// (eye - _ImpostorDepthNear) / (_ImpostorDepthFar - _ImpostorDepthNear) into a linear render texture.
Shader "Hidden/OpenWorld/ImpostorDepth"
{
    Properties
    {
        _MainTex ("", 2D) = "white" {}
        _Color ("", Color) = (1, 1, 1, 1)
        _Cutoff ("", Float) = 0.5
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    sampler2D _MainTex;
    float4 _MainTex_ST;
    fixed4 _Color;
    float _Cutoff, _ImpostorDepthNear, _ImpostorDepthFar;
    struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float eye : TEXCOORD1; };
    v2f vert(appdata_base v)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(v.vertex);
        o.uv = TRANSFORM_TEX(v.texcoord, _MainTex);
        o.eye = -UnityObjectToViewPos(v.vertex).z;
        return o;
    }
    float4 depth(v2f i)
    {
        float d = saturate((i.eye - _ImpostorDepthNear) / (_ImpostorDepthFar - _ImpostorDepthNear));
        return float4(d, d, d, 1);
    }
    float4 fragOpaque(v2f i) : SV_Target { return depth(i); }
    float4 fragCutout(v2f i) : SV_Target
    {
        clip(tex2D(_MainTex, i.uv).a * _Color.a - _Cutoff);
        return depth(i);
    }
    ENDCG
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass { Cull Off CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragOpaque
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" }
        Pass { Cull Off CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragCutout
            ENDCG }
    }
}
