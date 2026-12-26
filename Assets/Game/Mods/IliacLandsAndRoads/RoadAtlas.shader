// Project:         Daggerfall Unity
// Copyright:       Copyright (C) 2009-2016 Gavin Clayton
// License:         MIT License (http://www.opensource.org/licenses/mit-license.php)
// Web Site:        http://www.dfworkshop.net
// Project Page:    https://github.com/Interkarma/daggerfall-unity

Shader "Iliac/RoadAtlas" {
	Properties {
        _BiomeWeights ("Climate weights", 2D) = "black" {}
        _Biome1 ("Adjacent ground", 2D) = "white" {}
        _Biome2 ("Adjacent ground", 2D) = "white" {}
        _Biome3 ("Adjacent ground", 2D) = "white" {}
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
		_TileAtlasTex ("Tileset Atlas (RGB)", 2D) = "white" {}
		_TilemapTex("Tilemap (R)", 2D) = "red" {}
		_BumpMap("Normal Map", 2D) = "bump" {}
		_TilesetDim("Tileset Dimension (in tiles)", Int) = 16
		_TilemapDim("Tilemap Dimension (in tiles)", Int) = 128
		_MaxIndex("Max Tileset Index", Int) = 255
		_AtlasSize("Atlas Size (in pixels)", Float) = 2048.0
		_GutterSize("Gutter Size (in pixels)", Float) = 32.0
	}
	SubShader {
		Tags { "RenderType"="Opaque" }
		LOD 200

		CGPROGRAM
		#pragma target 3.0
		#pragma surface surf Lambert
		#pragma glsl

		sampler2D _TileAtlasTex;
		sampler2D _TilemapTex;
        sampler2D _BiomeWeights;
        sampler2D _Biome1;
        sampler2D _Biome2;
        sampler2D _Biome3;
        sampler2D _RoadMask, _RiverMask;
        float _HasRiver;
		sampler2D _BumpMap;
		uint _TilesetDim;
		uint _TilemapDim;
		uint _MaxIndex;
		float _AtlasSize;
		float _GutterSize;

		#include "../IliacHorizon/CliffStone.cginc"
        float4 _CliffOrigin;
        struct Input
		{
			float2 uv_MainTex;
            float3 worldPos;
			float2 uv_BumpMap;
		};

		void surf (Input IN, inout SurfaceOutput o)
		{
			float2 unwrappedUV = IN.uv_MainTex * _TilemapDim;

			// Get offset to tile in atlas
			uint index = tex2D(_TilemapTex, floor(unwrappedUV) / _TilemapDim).a * _MaxIndex + 0.5;
			uint xpos = index % _TilesetDim;
			uint ypos = index / _TilesetDim;
			float2 uv = float2(xpos, ypos) / _TilesetDim;

			// Offset to fragment position inside tile
			float2 offset = frac(unwrappedUV) / _GutterSize;
			uv += offset + _GutterSize / _AtlasSize;

			// Sample based on gradient and set output
			float2 uvr = unwrappedUV / _GutterSize;
			half4 c = tex2Dgrad(_TileAtlasTex, uv, ddx(uvr), ddy(uvr));
			// Interpolate the road field across tile boundaries. Use this terrain's
            // own seasonal archive for the verge, wheel tracks and stone.
            float2 lanes = tex2D(_RoadMask, (unwrappedUV + .5) / (_TilemapDim + 1.0)).rg;
            float2 gradX = ddx(uvr), gradY = ddy(uvr);
            float3 mixWeights = tex2D(_BiomeWeights, (IN.uv_MainTex * 32.0 + .5) / 33.0).rgb;
            float localWeight = saturate(1.0 - mixWeights.r - mixWeights.g - mixWeights.b);
            c *= localWeight;
            UNITY_BRANCH if (mixWeights.r > 0) c += mixWeights.r * tex2Dgrad(_Biome1, uv, ddx(uvr), ddy(uvr));
            UNITY_BRANCH if (mixWeights.g > 0) c += mixWeights.g * tex2Dgrad(_Biome2, uv, ddx(uvr), ddy(uvr));
            UNITY_BRANCH if (mixWeights.b > 0) c += mixWeights.b * tex2Dgrad(_Biome3, uv, ddx(uvr), ddy(uvr));
            o.Albedo = c.rgb;
            // Project the seasonal rock record onto steep faces so vertical
            // cliffs keep their texture scale. Blend both horizontal axes.
            float3 face = abs(cross(ddx(IN.worldPos), ddy(IN.worldPos)));
            face /= max(length(face), 1e-12);
            float cliff = 1.0 - smoothstep(.47, .77, face.y);
            float2 wallX = float2(unwrappedUV.y, IN.worldPos.y * .2);
            float2 wallZ = float2(unwrappedUV.x, IN.worldPos.y * .2);
            float2 gxX = ddx(wallX) / _GutterSize, gyX = ddy(wallX) / _GutterSize;
            float2 gxZ = ddx(wallZ) / _GutterSize, gyZ = ddy(wallZ) / _GutterSize;
            float cliffFade = 1.0-smoothstep(.009,.045,length(fwidth(IN.uv_MainTex)));
            UNITY_BRANCH if (cliff > 0)
            {
                half3 rockX = 0;
                float2 stoneX = float2(12,0)/_TilesetDim + frac(wallX)/_GutterSize + _GutterSize/_AtlasSize;
                UNITY_BRANCH if (localWeight > 0) rockX += localWeight * tex2Dgrad(_TileAtlasTex, stoneX, gxX, gyX).rgb;
                UNITY_BRANCH if (mixWeights.r > 0) rockX += mixWeights.r * tex2Dgrad(_Biome1, stoneX, gxX, gyX).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) rockX += mixWeights.g * tex2Dgrad(_Biome2, stoneX, gxX, gyX).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) rockX += mixWeights.b * tex2Dgrad(_Biome3, stoneX, gxX, gyX).rgb;
                half3 rockZ = 0;
                float2 stoneZ = float2(12,0)/_TilesetDim + frac(wallZ)/_GutterSize + _GutterSize/_AtlasSize;
                UNITY_BRANCH if (localWeight > 0) rockZ += localWeight * tex2Dgrad(_TileAtlasTex, stoneZ, gxZ, gyZ).rgb;
                UNITY_BRANCH if (mixWeights.r > 0) rockZ += mixWeights.r * tex2Dgrad(_Biome1, stoneZ, gxZ, gyZ).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) rockZ += mixWeights.g * tex2Dgrad(_Biome2, stoneZ, gxZ, gyZ).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) rockZ += mixWeights.b * tex2Dgrad(_Biome3, stoneZ, gxZ, gyZ).rgb;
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
                half3 soil = tex2Dgrad(_TileAtlasTex, float2(4, 0) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                half3 tracks = tex2Dgrad(_TileAtlasTex, float2(8, 13) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                half3 stone = tex2Dgrad(_TileAtlasTex, float2(8, 11) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                soil *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) soil += mixWeights.r * tex2Dgrad(_Biome1, float2(4, 0) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) soil += mixWeights.g * tex2Dgrad(_Biome2, float2(4, 0) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) soil += mixWeights.b * tex2Dgrad(_Biome3, float2(4, 0) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                tracks *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) tracks += mixWeights.r * tex2Dgrad(_Biome1, float2(8, 13) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) tracks += mixWeights.g * tex2Dgrad(_Biome2, float2(8, 13) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) tracks += mixWeights.b * tex2Dgrad(_Biome3, float2(8, 13) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                stone *= localWeight;
                UNITY_BRANCH if (mixWeights.r > 0) stone += mixWeights.r * tex2Dgrad(_Biome1, float2(8, 11) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.g > 0) stone += mixWeights.g * tex2Dgrad(_Biome2, float2(8, 11) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                UNITY_BRANCH if (mixWeights.b > 0) stone += mixWeights.b * tex2Dgrad(_Biome3, float2(8, 11) / _TilesetDim + offset + _GutterSize / _AtlasSize, gradX, gradY).rgb;
                float grain = (soil.r - soil.b - .12) * .095 + .023 * sin(unwrappedUV.x * 17 + unwrappedUV.y * 13);
                float verge = smoothstep(.08, .53, lanes.r + grain);
                float rut = smoothstep(.32, .72, lanes.r + grain);
                float paving = smoothstep(.36, .59, lanes.g + grain);
                half3 lane = lerp(soil, tracks, .67 * rut);
                o.Albedo = lerp(o.Albedo, lerp(lane, stone, paving), verge);
            }
            o.Alpha = c.a;
			o.Normal = UnpackNormal(tex2D(_BumpMap, IN.uv_BumpMap));
		}
		ENDCG
	}
	FallBack "Mobile/VertexLit"
}
