Shader "Iliac/RoadRiver"
{
    Properties
    {
        _RiverTint ("Water", Vector) = (.23,.4,.57,1)
    }
    SubShader
    {
        Tags { "Queue" = "Geometry+6" "RenderType" = "Opaque" }
        Cull Off
        Pass
        {
            Tags { "LightMode" = "ForwardBase" }
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "../IliacHorizon/SeaWaves.cginc"
            half4 _RiverTint;
            half4 _IliacRiverFogColor;
            float4 _IliacRiverFog;
            struct Varyings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 map : TEXCOORD1;
                float3 view : TEXCOORD2;
                half3 light : TEXCOORD3;
                half4 color : COLOR0;
                float2 cloud : TEXCOORD4;
                float2 current : TEXCOORD5;
            };
            Varyings vert(appdata_full v)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord.zw;
                o.map = v.texcoord.xy;
                o.current = v.texcoord1.xy;
                o.view = UnityObjectToViewPos(v.vertex);
                o.color = _RiverTint;
                o.light = max(0.0, ShadeSH9(half4(0,1,0,1))) + _IliacMoonColor * saturate(_IliacMoonDirection.y);
                o.cloud = IliacCloudUV(mul(unity_ObjectToWorld, v.vertex).xyz);
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                float2 mask = float2(i.uv.y, saturate((i.uv.y-.36)*.39));
                clip(mask.r - .36);
                i.light += _LightColor0.rgb * saturate(normalize(_WorldSpaceLightPos0.xyz).y) * IliacSunlight(i.cloud);
                half3 color = IliacRiver(i.color.rgb, i.map, length(i.view), mask.g * 52.0, i.cloud);
                float marine=saturate(-i.uv.x);
                if(marine>0) color=lerp(color,IliacSea(i.color.rgb,i.map,length(i.view),52,i.light),marine);
                // Two overlapping advection intervals keep ripples following
                // the sampled channel tangent without stretching at bends.
                float2 pos=i.map*819.2;
                float phase=frac(_Time.y*.17*_IliacWater.y);
                float other=frac(phase+.5);
                float2 drift=i.current*5.2;
                float2 a=pos-drift*phase,b=pos-drift*other;
                float blend=abs(phase*2-1);
                float noise=lerp(SeaNoise(a*.42),SeaNoise(b*.42),blend);
                float ripple=lerp(SeaNoise(a*1.13),SeaNoise(b*1.13),blend);
                float strength=(1-marine)*(1-smoothstep(130,950,length(i.view)))*
                    saturate(_IliacWater.x*_IliacWater.y)*saturate(length(i.current)*2);
                color*=1+strength*((noise-.5)*.28+(ripple-.5)*.13);
                float rapid=smoothstep(.72,.96,noise)*saturate(i.uv.x);
                color=lerp(color,half3(.56,.65,.67)*saturate(i.light),rapid*.24*_IliacWater.w*strength);
                color += IliacReflections(mul((float3x3)UNITY_MATRIX_I_V,-i.view), i.map, i.cloud, 1-marine);
                float depth = length(i.view);
                float mode = _IliacRiverFog.x;
                float visibility = 1.0;
                if (mode == 1.0)
                    visibility = saturate((_IliacRiverFog.z - depth) /
                        max(0.001, _IliacRiverFog.z - _IliacRiverFog.y));
                else if (mode >= 2.0)
                {
                    float d = depth * _IliacRiverFog.w;
                    visibility = exp(-(mode == 2.0 ? d : d * d));
                }
                return half4(lerp(_IliacRiverFogColor.rgb, color, visibility*(1.0+.45*(1.0-visibility))), 1.0);
            }
            ENDCG
        }
    }
}
