// Project:         Daggerfall Unity
// Copyright:       Copyright (C) 2009-2016 Gavin Clayton
// License:         MIT License (http://www.opensource.org/licenses/mit-license.php)
// Web Site:        http://www.dfworkshop.net
// Project Page:    https://github.com/Interkarma/daggerfall-unity
// Contributors:     Nystul

Shader "Iliac/RoadArray" {
    Properties {
        _BiomeWeights ("Climate weights", 2D) = "black" {}
        _Biome1 ("Adjacent ground", 2DArray) = "white" {}
        _Biome2 ("Adjacent ground", 2DArray) = "white" {}
        _Biome3 ("Adjacent ground", 2DArray) = "white" {}
        _RiverMask ("River", 2D) = "black" {}
        _RoadMask ("Road coverage", 2D) = "black" {}
        // These params are required to stop terrain system throwing errors
        // However we won't be using them as Unity likes to init these textures
        // and will overwrite any assignments we already made
        // TODO: Combine splat painting with tilemapping
        [HideInInspector] _MainTex("BaseMap (RGB)", 2D) = "white" {}
        [HideInInspector] _Control ("Control (RGBA)", 2D) = "red" {}
        [HideInInspector] _SplatTex3("Layer 3 (A)", 2D) = "white" {}
        [HideInInspector] _SplatTex2("Layer 2 (B)", 2D) = "white" {}
        [HideInInspector] _SplatTex1("Layer 1 (G)", 2D) = "white" {}
        [HideInInspector] _SplatTex0("Layer 0 (R)", 2D) = "white" {}

        // These params are used for our shader
        _TileTexArr("Tile Texture Array", 2DArray) = "white" {}
        _TileNormalMapTexArr("Tileset NormalMap Texture Array (RGBA)", 2DArray) = "bump" {}
        _TileParallaxMapTexArr("Tileset ParallaxMap Texture Array (R)", 2DArray) = "black" {}
        _Parallax("Parallax Scale", Range (0.005, 0.08)) = 0.01
        _TileMetallicGlossMapTexArr("Tileset MetallicGlossMap Texture Array (R)", 2DArray) = "black" {}
        _Smoothness("Smoothness", Range (0, 1)) = 0
        _TilemapTex("Tilemap (R)", 2D) = "red" {}
        _TilemapDim("Tilemap Dimension (in tiles)", Int) = 128
        _MaxIndex("Max Tileset Index", Int) = 255
    }
    SubShader {
        Tags { "RenderType"="Opaque" }
        LOD 200

        CGPROGRAM
        #pragma target 3.5
        #pragma surface surf BlinnPhong
        #pragma glsl
        #pragma multi_compile_local __ _NORMALMAP
        #pragma multi_compile_local __ _PARALLAXMAP
        #pragma multi_compile_local __ _METALLICGLOSSMAP

        UNITY_DECLARE_TEX2DARRAY(_TileTexArr);
        #ifdef _NORMALMAP
            UNITY_DECLARE_TEX2DARRAY(_TileNormalMapTexArr);
        #endif
        #ifdef _PARALLAXMAP
            UNITY_DECLARE_TEX2DARRAY(_TileParallaxMapTexArr);
            float _Parallax;
        #endif
        #ifdef _METALLICGLOSSMAP
            UNITY_DECLARE_TEX2DARRAY(_TileMetallicGlossMapTexArr);
            float _Smoothness;
        #endif

        sampler2D _TilemapTex;
        sampler2D _BiomeWeights;
        UNITY_DECLARE_TEX2DARRAY(_Biome1);
        UNITY_DECLARE_TEX2DARRAY(_Biome2);
        UNITY_DECLARE_TEX2DARRAY(_Biome3);
        sampler2D _RoadMask, _RiverMask;
        float _HasRiver;
        float4 _TileTexArr_TexelSize;
        uint _MaxIndex;
        uint _TilemapDim;

        #include "../IliacHorizon/CliffStone.cginc"
        float4 _CliffOrigin;
        struct Input
        {
            float2 uv_MainTex;
            float3 worldPos;
            #ifdef _PARALLAXMAP
                float3 viewDir;
            #endif
        };

        // compute all 4 posible configurations of terrain tiles (normal, rotated, flipped, rotated and flipped)
        // rotations and translations not conflated together, because OpenGL ES 2.0 only supports square matrices
        static float2x2 rotations[4] = {
            float2x2(1.0, 0.0, 0.0, 1.0),
            float2x2(0.0, 1.0, -1.0, 0.0),
            float2x2(-1.0, 0.0, 0.0, -1.0),
            float2x2(0.0, -1.0, 1.0, 0.0)
        };
        static float2 translations[4] = {
            float2(0.0, 0.0),
            float2(0.0, 1.0),
            float2(1.0, 1.0),
            float2(1.0, 0.0)
        };

        #define MIPMAP_BIAS (-0.5)

        inline float GetMipLevel(float2 iUV, float4 iTextureSize)
        {
            float2 dx = ddx(iUV * iTextureSize.z);
            float2 dy = ddy(iUV * iTextureSize.w);
            float d = max(dot(dx, dx), dot(dy,dy));
            return 0.5 * log2(d) + MIPMAP_BIAS;
        }

        void surf (Input IN, inout SurfaceOutput o)
        {
            float2 unwrappedUV = IN.uv_MainTex * _TilemapDim;

            // Get offset to tile in atlas
            uint tileData = tex2D(_TilemapTex, floor(unwrappedUV) / _TilemapDim).a * _MaxIndex + 0.5;
            uint tileIndex = tileData >> 2; // compute correct texture array index from data
            uint tileTransformation = tileData & 0x3;

            // Offset to fragment position inside tile
            float2 tileUV = frac(unwrappedUV);
            float2 transformedTileUV = mul(rotations[tileTransformation], tileUV) + translations[tileTransformation];

            // Sample based on gradient and set output
            float3 uv3 = float3(transformedTileUV, tileIndex);

            // Get mipmap level
            float mipMapLevel = GetMipLevel(unwrappedUV, _TileTexArr_TexelSize);

            // Get parallax offset
            #ifdef _PARALLAXMAP
                half height = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileParallaxMapTexArr, _TileParallaxMapTexArr, uv3, mipMapLevel).r;
                uv3.xy += ParallaxOffset(height, _Parallax, IN.viewDir);
            #endif

            // Albedo (colour) map
            half4 albedo = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, uv3, mipMapLevel);
            // Interpolate the road field across tile boundaries. Use this terrain's
            // own seasonal archive for the verge, wheel tracks and stone.
            float2 lanes = tex2D(_RoadMask, (unwrappedUV + .5) / (_TilemapDim + 1.0)).rg;
            float3 mixWeights = tex2D(_BiomeWeights, (IN.uv_MainTex * 32.0 + .5) / 33.0).rgb;
            float localWeight = saturate(1.0 - mixWeights.r - mixWeights.g - mixWeights.b);
            albedo *= localWeight;
            UNITY_BRANCH if (mixWeights.r > 0) albedo += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, uv3, mipMapLevel);
            UNITY_BRANCH if (mixWeights.g > 0) albedo += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, uv3, mipMapLevel);
            UNITY_BRANCH if (mixWeights.b > 0) albedo += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, uv3, mipMapLevel);
            o.Albedo = albedo.rgb;
            // Project the seasonal rock record onto steep faces so vertical
            // cliffs keep their texture scale. Blend both horizontal axes.
            float3 face = abs(cross(ddx(IN.worldPos), ddy(IN.worldPos)));
            face /= max(length(face), 1e-12);
            float cliff = 1.0 - smoothstep(.47, .77, face.y);
            float2 wallX = float2(unwrappedUV.y, IN.worldPos.y * .2);
            float2 wallZ = float2(unwrappedUV.x, IN.worldPos.y * .2);
            float lodX = GetMipLevel(wallX, _TileTexArr_TexelSize);
            float lodZ = GetMipLevel(wallZ, _TileTexArr_TexelSize);
            float cliffFade = 1.0-smoothstep(.009,.045,length(fwidth(IN.uv_MainTex)));
            UNITY_BRANCH if (cliff > 0)
            {
                half3 rockX = 0;
                UNITY_BRANCH if (localWeight > 0) rockX += localWeight * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, float3(frac(wallX),3), lodX).rgb;
                UNITY_BRANCH if (mixWeights.r > 0) rockX += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, float3(frac(wallX),3), lodX).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) rockX += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, float3(frac(wallX),3), lodX).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) rockX += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, float3(frac(wallX),3), lodX).rgb;
                half3 rockZ = 0;
                UNITY_BRANCH if (localWeight > 0) rockZ += localWeight * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, float3(frac(wallZ),3), lodZ).rgb;
                UNITY_BRANCH if (mixWeights.r > 0) rockZ += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, float3(frac(wallZ),3), lodZ).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) rockZ += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, float3(frac(wallZ),3), lodZ).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) rockZ += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, float3(frac(wallZ),3), lodZ).rgb;
                float2 weights = face.xz * face.xz;
                half3 stoneFace = lerp(rockZ, rockX, weights.x / max(.001, weights.x+weights.y));
                float2 map = _CliffOrigin.xy + IN.uv_MainTex * float2(1,-1);
                stoneFace = CliffStone(stoneFace,map,IN.worldPos.y-unity_ObjectToWorld._m13,cliffFade);
                o.Albedo = lerp(o.Albedo, stoneFace, cliff);
            }
            UNITY_BRANCH if (_HasRiver > .5)
            {
                float wet = tex2D(_RiverMask, (unwrappedUV + .5) / (_TilemapDim + 1.0)).a;
                half3 gravel = lerp(o.Albedo * .67, half3(.22,.19,.15), wet);
                o.Albedo = lerp(o.Albedo,gravel,smoothstep(.02,.58,wet));
            }
            UNITY_BRANCH if (lanes.r > 0)
            {
                half3 soil = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, float3(tileUV, 1), mipMapLevel).rgb;
                half3 tracks = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, float3(tileUV, 54), mipMapLevel).rgb;
                half3 stone = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileTexArr, _TileTexArr, float3(tileUV, 46), mipMapLevel).rgb;
                soil *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) soil += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, float3(tileUV, 1), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) soil += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, float3(tileUV, 1), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) soil += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, float3(tileUV, 1), mipMapLevel).rgb;
                tracks *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) tracks += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, float3(tileUV, 54), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) tracks += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, float3(tileUV, 54), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) tracks += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, float3(tileUV, 54), mipMapLevel).rgb;
                stone *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) stone += mixWeights.r * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome1, _Biome1, float3(tileUV, 46), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) stone += mixWeights.g * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome2, _Biome2, float3(tileUV, 46), mipMapLevel).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) stone += mixWeights.b * UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_Biome3, _Biome3, float3(tileUV, 46), mipMapLevel).rgb;
                float grain = (soil.r - soil.b - .12) * .095 + .023 * sin(unwrappedUV.x * 17 + unwrappedUV.y * 13);
                float verge = smoothstep(.08, .53, lanes.r + grain);
                float rut = smoothstep(.32, .72, lanes.r + grain);
                float paving = smoothstep(.36, .59, lanes.g + grain);
                half3 lane = lerp(soil, tracks, .67 * rut);
                o.Albedo = lerp(o.Albedo, lerp(lane, stone, paving), verge);
            }
            o.Alpha = albedo.a;

            // Normal map
            #ifdef _NORMALMAP
                o.Normal = UnpackNormal(UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileNormalMapTexArr, _TileNormalMapTexArr, uv3, mipMapLevel));
            #endif

            // Very rough approximation of metallic map using gloss and specular
            #ifdef _METALLICGLOSSMAP
                half4 metallicMap = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_TileMetallicGlossMapTexArr, _TileMetallicGlossMapTexArr, uv3, mipMapLevel);
                o.Gloss = 1 - metallicMap.r;
                o.Specular = _Smoothness;
            #endif
        }
        ENDCG
    }
    FallBack "Diffuse"
}
