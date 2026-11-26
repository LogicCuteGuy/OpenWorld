// One camera-facing card per far chunk (level 0) or per block of chunks (level 1), drawn from a baked
// hemi-octahedral atlas (lighting baked in). A whole page is one mesh = one draw call. Each card hides itself by
// the same Chebyshev ring rule as OpenWorld, so Udon never toggles impostors.
//
// Vertex data (written by ImpostorBaker): position = centre, uv0.xy = card corner (-1..1), uv0.z = radius,
// uv1 = atlas rect (offset xy, size zw), uv2.xy = chunk coordinate (level 0) or block coordinate (level 1).
Shader "OpenWorld/Impostor"
{
    Properties
    {
        _MainTex ("Atlas", 2D) = "white" {}
        _Frames ("Frames Per Side", Float) = 8
        _Cutoff ("Coverage Cutoff", Range(0, 1)) = 0.3
        _ChunkOrigin ("Grid Origin", Vector) = (0, 0, 0, 0)
        _ChunkSize ("Chunk Size", Float) = 32
        _MidRings ("Hide Within Ring", Float) = 3
        _Level ("Level (0 chunk, 1 block)", Float) = 0
        _BlockChunks ("Chunks Per Block Side", Float) = 4
        _MergeRings ("Merge Ring (blocks)", Float) = 1
    }
    SubShader
    {
        Tags { "Queue" = "AlphaTest" "RenderType" = "TransparentCutout" "DisableBatching" = "True" "IgnoreProjector" = "True" }
        Pass
        {
            Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _Frames, _Cutoff, _ChunkSize, _MidRings, _Level, _BlockChunks, _MergeRings;
            float4 _ChunkOrigin;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 uv0 : TEXCOORD0;
                float4 uv1 : TEXCOORD1;
                float2 uv2 : TEXCOORD2;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;
                float4 rect : TEXCOORD1;
                float4 centerRadius : TEXCOORD2;
                UNITY_FOG_COORDS(3)
            };

            // Must match ImpostorBaker.VecToHemiOct / HemiOctToVec / FrameBasis.
            float2 VecToHemiOct(float3 v)
            {
                v.xz /= abs(v.x) + abs(v.y) + abs(v.z);
                return float2(v.x + v.z, v.x - v.z);
            }

            float3 HemiOctToVec(float2 e)
            {
                float2 t = float2(e.x + e.y, e.x - e.y) * 0.5;
                return normalize(float3(t.x, 1.0 - abs(t.x) - abs(t.y), t.y));
            }

            void FrameBasis(float3 d, out float3 right, out float3 up)
            {
                float3 up0 = abs(d.y) > 0.999 ? float3(0, 0, 1) : float3(0, 1, 0);
                right = normalize(cross(d, up0));
                up = cross(right, d);
            }

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                float3 c = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1)).xyz;
                // Each chunk shows as exactly one of: real geometry (chunk ring <= mid), its chunk impostor
                // (chunk ring > mid, block ring <= merge) or its block impostor (block ring > merge).
                float2 cam = floor((_WorldSpaceCameraPos.xz - _ChunkOrigin.xz) / _ChunkSize);
                float2 camBlock = floor(cam / _BlockChunks);
                bool hide;
                if (_Level < 0.5)
                {
                    float2 chunkDelta = abs(cam - v.uv2);
                    float2 blockDelta = abs(camBlock - floor(v.uv2 / _BlockChunks));
                    hide = max(chunkDelta.x, chunkDelta.y) <= _MidRings || max(blockDelta.x, blockDelta.y) > _MergeRings;
                }
                else
                {
                    float2 blockDelta = abs(camBlock - v.uv2);
                    hide = max(blockDelta.x, blockDelta.y) <= _MergeRings;
                }
                if (hide)
                {
                    o.pos = float4(0, 0, 0, 1); // all four corners collapse: zero-area card, nothing rasterised
                    return o;
                }
                float r = v.uv0.z;
                float3 toCam = normalize(_WorldSpaceCameraPos - c);
                float3 right, up;
                FrameBasis(toCam, right, up);
                // 1.15: a sphere's silhouette is a bit wider than its radius when seen in perspective.
                float3 world = c + (right * v.uv0.x + up * v.uv0.y) * r * 1.15;
                o.pos = UnityWorldToClipPos(world);
                o.world = world;
                o.rect = v.uv1;
                o.centerRadius = float4(c, r);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }

            // Atlas alpha: 0 = empty, else 1 + 254 * depth; depth 0.5 = plane through the chunk centre (ImpostorBaker).
            // Returns rgb and coverage (0/1) in a.
            float4 SampleFrame(float2 idx, float3 O, float3 R, float r, float4 rect)
            {
                float3 d = HemiOctToVec(idx / (_Frames - 1) * 2 - 1);
                float3 right, up;
                FrameBasis(d, right, up);
                float dd = dot(R, d);
                float od = dot(O, d);
                float2 scale = rect.zw / _Frames;

                // First guess: the ray hits the plane through the centre. If that lands on empty atlas (common
                // near the edge of wide flat content), retry with planes behind and in front of the centre.
                float3 h = O + R * (-od / dd);
                float2 fuv = float2(dot(h, right), dot(h, up)) / (2 * r) + 0.5;
                float2 g0 = ddx(fuv) * scale;
                float2 g1 = ddy(fuv) * scale;
                float4 col = tex2Dgrad(_MainTex, rect.xy + scale * (idx + saturate(fuv)), g0, g1);
                for (int s = 0; s < 2; s++)
                {
                    if (col.a > 0.004) break;
                    h = O + R * (((s == 0 ? -0.5 : 0.5) * r - od) / dd);
                    fuv = float2(dot(h, right), dot(h, up)) / (2 * r) + 0.5;
                    col = tex2Dgrad(_MainTex, rect.xy + scale * (idx + saturate(fuv)), g0, g1);
                }

                // Two parallax steps: move to the plane at the stored depth and sample again.
                for (int k = 0; k < 2; k++)
                {
                    if (col.a <= 0.004) break;
                    float depth = saturate((col.a * 255 - 1) / 254);
                    h = O + R * ((r * (1 - 2 * depth) - od) / dd);
                    fuv = float2(dot(h, right), dot(h, up)) / (2 * r) + 0.5;
                    col = tex2Dgrad(_MainTex, rect.xy + scale * (idx + saturate(fuv)), g0, g1);
                }
                float inside = all(fuv >= 0) * all(fuv <= 1);
                return float4(col.rgb, step(0.004, col.a) * inside);
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float3 c = i.centerRadius.xyz;
                float r = i.centerRadius.w;
                float3 O = _WorldSpaceCameraPos - c;
                float3 R = normalize(i.world - _WorldSpaceCameraPos);
                float3 view = normalize(O);
                view.y = max(view.y, 0.0001); // hemisphere only: views from below use the horizon frames

                float2 g = (VecToHemiOct(view) * 0.5 + 0.5) * (_Frames - 1);
                float2 b = min(floor(g), _Frames - 2);
                float2 f = g - b;
                float2 b2; float3 w;
                if (f.x > f.y) { b2 = b + float2(1, 0); w = float3(1 - f.x, f.x - f.y, f.y); }
                else           { b2 = b + float2(0, 1); w = float3(1 - f.y, f.y - f.x, f.x); }

                float4 s0 = SampleFrame(b, O, R, r, i.rect);
                float4 s1 = SampleFrame(b2, O, R, r, i.rect);
                float4 s2 = SampleFrame(b + 1, O, R, r, i.rect);
                // Coverage-weighted blend: empty samples don't darken the colour.
                float3 cw = w * float3(s0.a, s1.a, s2.a);
                float cover = cw.x + cw.y + cw.z;
                clip(cover - _Cutoff);
                float4 col = float4((s0.rgb * cw.x + s1.rgb * cw.y + s2.rgb * cw.z) / max(cover, 0.001), 1);
                UNITY_APPLY_FOG(i.fogCoord, col);
                return col;
            }
            ENDCG
        }
    }
}
