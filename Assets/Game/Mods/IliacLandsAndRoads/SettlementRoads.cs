using System.Collections.Generic;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Utility;
using UnityEngine;
using Unity.Jobs;
using Unity.Collections;

namespace IliacLandsAndRoads
{
    internal sealed class SettlementRoads : DefaultTerrainTexturing
    {
        readonly ITerrainTexturing wilderness;
        readonly LandsTerrain valleys;
        public SettlementRoads(ITerrainTexturing wilderness=null,LandsTerrain valleys=null)
        {
            this.wilderness=wilderness;
            this.valleys=valleys;
        }

        JobHandle Ground(ITerrainSampler sampler,ref MapPixelData pixel,JobHandle dependency,bool march)
        {
            return wilderness!=null ? wilderness.ScheduleAssignTilesJob(sampler,ref pixel,dependency,march)
                : base.ScheduleAssignTilesJob(sampler,ref pixel,dependency,march);
        }

        public override JobHandle ScheduleAssignTilesJob(ITerrainSampler sampler, ref MapPixelData pixel,
            JobHandle dependencies, bool march = true)
        {
            if(valleys!=null) dependencies=valleys.PrepareValleys(ref pixel,dependencies);
            DFBlock[] blocks = null;
            DFLocation location = default;
            if (pixel.hasLocation)
            {
                location = DaggerfallUnity.Instance.ContentReader.MapFileReader.GetLocation(pixel.mapRegionIndex, pixel.mapLocationIndex);
                if (location.MapTableData.LocationType == DFRegion.LocationTypes.TownCity ||
                    (RegionalRoads.VillageThroughRoads && RegionalRoads.IsRoadSettlement(location)))
                    blocks = RMBLayout.GetLocationBuildingData(location);
            }
            var original = RoadMaterials.Enabled && pixel.hasLocation ? pixel.tilemapData.ToArray() : null;
            NativeArray<byte> edges;
            dependencies = RegionalRoads.Paint(ref pixel, blocks, location, sampler, dependencies, lookupTable, out edges);
            RegionalRoads.AddBypass(ref pixel, location, sampler, dependencies, lookupTable, ref edges);
            // Let DFU generate the original seasonal ground underneath the road.
            if (RoadMaterials.Enabled)
            {
                if (RegionalRoads.HasCoverage(pixel))
                {
                    if (original != null) pixel.tilemapData.CopyFrom(original);
                    else for (int i = 0; i < pixel.tilemapData.Length; i++) pixel.tilemapData[i] = 0;
                }
                if (LandsTerrain.Rivers != null)
                    dependencies = RegionalRoads.Carve(ref pixel,sampler,dependencies);
                return Ground(sampler, ref pixel, dependencies, march);
            }
            var textured = Ground(sampler, ref pixel, dependencies, march);
            if (!edges.IsCreated)
                return textured;
            var transitions = new NativeArray<byte>(16, Allocator.TempJob);
            for (int i = 0; i < transitions.Length; i++)
                transitions[i] = lookupTable[16 + i];
            pixel.nativeArrayList.Add(transitions);
            return new BlendRoadEdges { Edges = edges, Tiles = pixel.tilemapData, Transitions = transitions }
                .Schedule(edges.Length, 64, textured);
        }

        struct BlendRoadEdges : IJobParallelFor
        {
            [ReadOnly] public NativeArray<byte> Edges;
            [ReadOnly] public NativeArray<byte> Transitions;
            public NativeArray<byte> Tiles;

            public void Execute(int index)
            {
                int road = Edges[index];
                if (road == 0)
                    return;
                byte tile = Tiles[index];
                for (int natural = 0; natural < 15; natural++)
                {
                    if (tile != Transitions[natural])
                        continue;
                    int combined = natural | road;
                    Tiles[index] = combined == 15 ? RegionalRoads.DirtTile : Transitions[combined];
                    return;
                }
            }
        }
    }

    internal static partial class RegionalRoads
    {
        static readonly System.Collections.Generic.Dictionary<Vector2Int,LandsTerrain.Channel> streams =
            new System.Collections.Generic.Dictionary<Vector2Int,LandsTerrain.Channel>();

        internal static JobHandle Carve(ref MapPixelData p, ITerrainSampler sampler, JobHandle deps)
        {
            var key = new Vector2Int(p.mapPixelX,p.mapPixelY);
            var mask = LandsTerrain.Rivers.Survey(key.x,key.y,p.hasLocation ? p.locationRect : default);
            streams.Remove(key);
            if (mask == null) return deps;
            if (streams.Count >= 512) streams.Clear();
            streams[key] = mask;
            var bed = new NativeArray<byte>(mask.Wet,Allocator.TempJob);
            p.nativeArrayList.Add(bed);
            var levels = new NativeArray<float>(mask.Level,Allocator.TempJob);
            p.nativeArrayList.Add(levels);
            var world = GameManager.HasInstance ? GameManager.Instance.StreamingWorld : null;
            float terrainScale = world ? world.TerrainScale : TerrainHelper.defaultTerrainScale;
            return new LandsTerrain.Incise {
                Heights=p.heightmapData, Wet=bed, Level=levels, Scale=1f/sampler.MaxTerrainHeight, Dimension=sampler.HeightmapDimension,
                Depth=LandsTerrain.Channel.Depth/(sampler.MaxTerrainHeight*terrainScale), Sea=sampler.OceanElevation/sampler.MaxTerrainHeight
            }.Schedule(p.heightmapData.Length,64,deps);
        }

        internal static LandsTerrain.Channel TakeRiver(DaggerfallTerrain t)
        {
            var key = new Vector2Int(t.MapPixelX,t.MapPixelY);
            if (!streams.TryGetValue(key,out var water)) return null;
            streams.Remove(key);
            // Mask dry margins and unsupported water on steep slopes.
            // The final terrain is read-only here.
            var heights=t.MapData.heightmapSamples;
            int last=heights.GetLength(0)-1;
            float maxHeight=DaggerfallUnity.Instance.TerrainSampler.MaxTerrainHeight;
            for(int i=0;i<water.Wet.Length;i++)
            {
                if(water.Wet[i]==0) continue;
                int x=i%(Side+1)*last/Side,y=i/(Side+1)*last/Side;
                float depth=(water.Level[i]-heights[y,x]*maxHeight)*t.TerrainScale;
                // Keep the interpolated .36 shoreline slightly inside the
                // submerged contour instead of clipping dry vertices in steps.
                float support=Mathf.Min(.32f+depth*.85f,3-depth);
                water.Wet[i]=(byte)Mathf.Min(water.Wet[i],255*Mathf.Clamp01(support));
            }
            for (int y=0; y<Side; y++)
            for (int x=0; x<Side; x++)
            {
                int i = x+y*(Side+1), j=i+Side+1;
                if (water.Wet[i]+water.Wet[i+1]+water.Wet[j]+water.Wet[j+1]>100)
                    t.MapData.tilemapSamples[x,y] = 0;
            }
            return water;
        }

        internal static bool HasCoverage(MapPixelData p)
        {
            var key = new Vector2Int(p.mapPixelX,p.mapPixelY);
            if (!surfaces.TryGetValue(key, out var s) || s.Coverage == null) return false;
            if (connections.TryGetValue(key, out var exits))
                s.MatchBorders(exits, CornerLinks(key));
            return true;
        }

        internal static byte[] TakeCoverage(DaggerfallTerrain terrain)
        {
            if (!surfaces.TryGetValue(new Vector2Int(terrain.MapPixelX,terrain.MapPixelY), out var s))
                return null;
            var data = s.Coverage;
            if (data == null) return null;
            s.Coverage = null;
            // Keep the corridor clear for DFU nature and vegetation mods.
            for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                int i = 2*(x+y*(Side+1)), j = i+2*(Side+1);
                if (data[i]+data[i+2]+data[j]+data[j+2] > 170)
                    terrain.MapData.tilemapSamples[x,y] = data[i+1] > 120 ? PavedTile : DirtTile;
            }
            return data;
        }
    }

    // A map pixel covers [x,x+1] and [y-1,y]. Weights depend only on world
    // coordinates so neighbouring terrains agree even at four-way corners.
    internal sealed class BiomePatch
    {
        public readonly int[] Archives = new int[4];
        readonly Vector4[] weights = new Vector4[9];
        readonly Vector4[] trees = new Vector4[9];
        public bool HasForest { get; private set; }
        readonly int x, y;
        public int Count { get; private set; }

        public BiomePatch(int x, int y, bool winter)
        {
            this.x = x;
            this.y = y;
            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            for (int k = 0; k < 9; k++)
            {
                int i = (k+4)%9;
                int climate = maps.GetClimateIndex(Mathf.Clamp(x+i%3-1, MapsFile.MinMapPixelX, MapsFile.MaxMapPixelX-1),
                    Mathf.Clamp(y+1-i/3, MapsFile.MinMapPixelY, MapsFile.MaxMapPixelY-1));
                var info = MapsFile.GetWorldClimateSettings(climate);
                int archive = RoadMaterials.Archive!=null ? RoadMaterials.Archive(climate) : info.GroundArchive + (winter && info.ClimateType != DFLocation.ClimateBaseType.Desert ? 1 : 0);
                int slot = 0;
                while (slot < Count && Archives[slot] != archive) slot++;
                if (slot == Count) Archives[Count++] = archive;
                weights[i][slot] = 1;
                var kind = (MapsFile.Climates)climate;
                if (kind == MapsFile.Climates.Woodlands || kind == MapsFile.Climates.MountainWoods ||
                    kind == MapsFile.Climates.HauntedWoodlands || kind == MapsFile.Climates.Rainforest)
                {
                    trees[i].x = 1;
                    HasForest = true;
                }
                trees[i].y = info.ClimateType == DFLocation.ClimateBaseType.Desert ? .25f : 1f;
            }
        }

        public Vector4 At(float u, float v) { return Sample(weights,u,v); }
        public Vector4 Forest(float u, float v) { return Sample(trees,u,v); }

        Vector4 Sample(Vector4[] values, float u, float v)
        {
            float a = x+u, b = y-v;
            u += .14f * (Mathf.PerlinNoise(a*4f,b*4f)-.5f);
            v += .14f * (Mathf.PerlinNoise(b*4f+17f,a*4f)-.5f);
            int i = (u < .5f ? 0 : 1) + (v < .5f ? 0 : 3);
            float s = Mathf.SmoothStep(0,1,.5f+(u-i%3)*1.7f);
            float t = Mathf.SmoothStep(0,1,.5f+(v-i/3)*1.7f);
            return Vector4.Lerp(Vector4.Lerp(values[i], values[i+1], s),
                Vector4.Lerp(values[i+3],values[i+4],s),t);
        }
    }

    internal sealed class RoadMaterials : ITerrainMaterialProvider
    {
        readonly ITerrainMaterialProvider stock;
        readonly Shader shader;
        public static bool Enabled { get { return DaggerfallUnity.Instance.TerrainMaterialProvider is RoadMaterials; } }

        internal static System.Func<int,int> Archive;
        public RoadMaterials(ITerrainMaterialProvider stock, Shader shader,bool biomes=false)
        {
            this.stock = stock;
            if(biomes)
            {
                // Both WoD providers use the same inherited seasonal lookup.
                var lookup=stock.GetType().GetMethod("GetGroundArchive",
                    System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|
                    System.Reflection.BindingFlags.Public,null,new[]{typeof(int)},null);
                if(lookup!=null && lookup.ReturnType==typeof(int))
                    Archive=(System.Func<int,int>)System.Delegate.CreateDelegate(typeof(System.Func<int,int>),stock,lookup,false);
                if(Archive==null) Debug.LogWarning("[Lands] Biomes archive lookup unavailable.");
            }
            this.shader = shader;
        }

        public Material CreateMaterial() { return stock.CreateMaterial(); }

        public void PromoteMaterial(DaggerfallTerrain terrain, TerrainMaterialData data)
        {
            stock.PromoteMaterial(terrain, data);
            var water = RegionalRoads.TakeRiver(terrain);
            var pixels = RegionalRoads.TakeCoverage(terrain);
            var owner = terrain.GetComponent<RoadTexture>();
            if (owner && owner.Samples != terrain.MapData.tilemapSamples) owner.Release();
            if (water != null)
            {
                if (!owner) owner = terrain.gameObject.AddComponent<RoadTexture>();
                owner.UploadRiver(water,terrain);
            }
            if (pixels != null)
            {
                if (!owner) owner = terrain.gameObject.AddComponent<RoadTexture>();
                owner.Upload(pixels);
            }

            var dfu = DaggerfallUnity.Instance;
            var patch = new BiomePatch(terrain.MapPixelX,terrain.MapPixelY,
                dfu.WorldTime.Now.SeasonValue == DaggerfallDateTime.Seasons.Winter);
            // Cliffs also occur on wilderness tiles without roads or rivers.
            if (!owner) owner = terrain.gameObject.AddComponent<RoadTexture>();
            owner.Samples = terrain.MapData.tilemapSamples;
            owner.QueueVegetation(water?.Wet,pixels);
            data.Material.shader = shader;
            data.Material.SetVector("_CliffOrigin",new Vector4(terrain.MapPixelX,terrain.MapPixelY,0,0));
            data.Material.SetFloat("_HasRiver",owner.River ? 1f : 0f);
            data.Material.SetTexture("_RiverMask", owner.River ? owner.River : Texture2D.blackTexture);
            data.Material.SetTexture("_RoadMask", owner.Mask ? owner.Mask : Texture2D.blackTexture);
            bool array = data.Material.HasProperty("_TileTexArr");
            string source = array ? "_TileTexArr" : "_TileAtlasTex";
            data.Material.SetTexture("_BiomeWeights", patch.Count > 1 ? owner.Blend(patch) : Texture2D.blackTexture);
            for (int i = 1; i <= 3; i++)
            {
                Texture tex = data.Material.GetTexture(source);
                if (i < patch.Count)
                {
                    var mat = array ? dfu.MaterialReader.GetTerrainTextureArrayMaterial(patch.Archives[i])
                        : dfu.MaterialReader.GetTerrainTilesetMaterial(patch.Archives[i]);
                    if (mat) tex = mat.GetTexture(source);
                }
                data.Material.SetTexture("_Biome"+i, tex);
            }
        }
    }

    internal sealed class RoadTexture : MonoBehaviour
    {
        public Texture2D Mask, River;
        static int riverReports;
        public void UploadRiver(LandsTerrain.Channel channel, DaggerfallTerrain tile)
        {
            const int dim = RegionalRoads.Side + 1;
            if (!River) River = new Texture2D(dim,dim,TextureFormat.Alpha8,false,true)
                { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };

            River.LoadRawTextureData(channel.Wet);
            River.Apply(false);
            if (surface) Destroy(surface);
            var vertices = new List<Vector3>();
            var flow = new List<Vector4>();
            var current = new List<Vector2>();
            var triangles = new List<int>();
            var used = new Dictionary<int,int>();
            float step = MapsFile.WorldMapTerrainDim * MeshReader.GlobalScale / RegionalRoads.Side;
            var heights = tile.MapData.heightmapSamples;
            int last = heights.GetLength(0)-1;
            var sampler = DaggerfallUnity.Instance.TerrainSampler;
            float vertical = sampler.MaxTerrainHeight*tile.TerrainScale;
            int exposed=0;
            int Vertex(int id)
            {
                if (used.TryGetValue(id,out int found)) return found;
                int x = id%dim*last/(dim-1), y = id/dim*last/(dim-1);
                float level = channel.Level[id]*tile.TerrainScale;
                float rapid = Mathf.Clamp01(Mathf.Abs(heights[y,x]-heights[Mathf.Min(last,y+1),x])*vertical/step);
                int index = vertices.Count;
                used.Add(id,index);
                vertices.Add(new Vector3(id%dim*step,level,id/dim*step));
                var dir = new Vector2(tile.MapPixelX+id%dim/(float)(dim-1),tile.MapPixelY-id/dim/(float)(dim-1));
                float coverage = channel.Wet[id]/255f;
                if (coverage>.36f && level>heights[y,x]*vertical) exposed++;
                float marine=1-Mathf.SmoothStep(0,1,(level-sampler.OceanElevation*tile.TerrainScale-.18f)/1.8f);
                current.Add(channel.Flow[id]);
                flow.Add(new Vector4(dir.x,dir.y,marine>0 ? -marine : rapid,coverage));
                return index;
            }
            var wet = channel.Wet;
            for (int y=0;y<dim-1;y++)
            for (int x=0;x<dim-1;x++)
            {
                int i = x+y*dim, j = i+dim;
                if (Mathf.Max(Mathf.Max(wet[i],wet[i+1]),Mathf.Max(wet[j],wet[j+1]))<64) continue;
                if (channel.Level[i]<=0 || channel.Level[i+1]<=0 || channel.Level[j]<=0 || channel.Level[j+1]<=0) continue;
                int a=Vertex(i), b=Vertex(i+1), c=Vertex(j), d=Vertex(j+1);
                triangles.Add(a); triangles.Add(c); triangles.Add(b);
                triangles.Add(b); triangles.Add(c); triangles.Add(d);
            }
            if (vertices.Count==0) return;
            nativeTerrain = tile.GetComponent<Terrain>();
            if (nativeTerrain && !sheet)
            {
                originalError = nativeTerrain.heightmapPixelError;
                nativeTerrain.heightmapPixelError = Mathf.Min(originalError,.35f);
            }
            if (!sheet)
            {
                sheet = new GameObject("River");
                sheet.layer = tile.gameObject.layer;
                sheet.transform.SetParent(tile.transform,false);
                sheet.AddComponent<MeshFilter>();
                var renderer = sheet.AddComponent<MeshRenderer>();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                if (!riverMaterial)
                {
                    riverMaterial = new Material(LandsTerrain.WaterShader);
                    if (Shader.GetGlobalFloat("_IliacHasWaterSettings")==0)
                        Shader.SetGlobalVector("_IliacWater",Vector4.one);
                }
                riverMaterial.SetVector("_RiverTint", new Color(.23f,.40f,.57f));
                renderer.sharedMaterial = riverMaterial;
            }
            surface = new Mesh { name="River surface" };
            surface.SetVertices(vertices);
            surface.SetUVs(0,flow);
            surface.SetUVs(1,current);
            surface.SetTriangles(triangles,0);
            sheet.GetComponent<MeshFilter>().sharedMesh = surface;
            if (riverReports<12)
            {
                riverReports++;
                Debug.Log($"[Lands: Rivers] World tile ({tile.MapPixelX}, {tile.MapPixelY}), triangles={triangles.Count/3}, exposed vertices={exposed}");
            }
        }
        public byte[,] Samples;
        public void Upload(byte[] pixels)
        {
            const int dim = RegionalRoads.Side + 1;
            if (!Mask) Mask = new Texture2D(dim, dim, TextureFormat.RG16, false, true)
                { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            Mask.LoadRawTextureData(pixels);
            Mask.Apply(false);
        }
        byte[] grassMask;
        internal bool HasMask => grassMask!=null;
        internal bool BlocksTree(int x,int y)
        {
            return grassMask!=null && grassMask[x+y*(RegionalRoads.Side+1)]>32;
        }
        Coroutine cleanup;
        public void QueueVegetation(byte[] water,byte[] road)
        {
            if(water!=null || road!=null)
            {
                const int dim=RegionalRoads.Side+1;
                grassMask=new byte[dim*dim];
                for(int i=0;i<grassMask.Length;i++)
                {
                    // RG16 stores road coverage in red, paving type in green.
                    int path=road==null ? 0 : road[2*i];
                    grassMask[i]=(byte)System.Math.Max(path,water==null ? 0 : water[i]);
                }
            }
            ScheduleGrassCleanup();
        }

        void OnEnable() { ScheduleGrassCleanup(); }
        void OnDisable() { CancelCleanup(); }
        void CancelCleanup()
        {
            if(cleanup!=null) StopCoroutine(cleanup);
            cleanup=null;
        }
        void ScheduleGrassCleanup()
        {
            if(grassMask==null || !isActiveAndEnabled) return;
            CancelCleanup();
            cleanup=StartCoroutine(ClearGrass(grassMask));
        }

        // Real Grass subscribes to promotion after the material is ready.
        // Repeat after deferred painting, including reactivated terrain.
        System.Collections.IEnumerator ClearGrass(byte[] mask)
        {
            yield return null;
            if(grassMask!=mask) yield break;
            var terrain=GetComponent<Terrain>();
            ClearDetails(terrain,mask);
            yield return new WaitForSecondsRealtime(.8f);
            if(grassMask==mask) ClearDetails(terrain,mask);
            cleanup=null;
        }

        internal static void ClearDetails(Terrain terrain, byte[] mask)
        {
            if (!terrain || !terrain.terrainData || mask == null) return;
            var data = terrain.terrainData;
            int w = data.detailWidth, h = data.detailHeight;
            if (w==0 || h==0) return;
            const int side = RegionalRoads.Side, dim = side+1;
            int xmin=side, xmax=0, ymin=side, ymax=0;
            for (int i=0;i<mask.Length;i++)
            {
                if (mask[i]<45) continue;
                xmin=Mathf.Min(xmin,i%dim); xmax=Mathf.Max(xmax,i%dim);
                ymin=Mathf.Min(ymin,i/dim); ymax=Mathf.Max(ymax,i/dim);
            }
            if (xmin>xmax) return;
            int left=Mathf.Max(0,(xmin-1)*w/side), bottom=Mathf.Max(0,(ymin-1)*h/side);
            int width=Mathf.Min(w,Mathf.CeilToInt((xmax+1)*w/(float)side))-left;
            int height=Mathf.Min(h,Mathf.CeilToInt((ymax+1)*h/(float)side))-bottom;
            foreach (int layer in data.GetSupportedLayers(left,bottom,width,height))
            {
                int[,] details=data.GetDetailLayer(left,bottom,width,height,layer);
                bool changed=false;
                for (int y=0;y<height;y++)
                for (int x=0;x<width;x++)
                {
                    if (details[y,x]==0) continue;
                    int i=(left+x)*side/w+dim*((bottom+y)*side/h);
                    if (mask[i]+mask[i+1]+mask[i+dim]+mask[i+dim+1]<100) continue;
                    details[y,x]=0;
                    changed=true;
                }
                if (changed) data.SetDetailLayer(left,bottom,layer,details);
            }
        }

        static Material riverMaterial;
        Terrain nativeTerrain;
        float originalError;
        Mesh surface;
        GameObject sheet;
        public void Release()
        {
            CancelCleanup();
            grassMask = null;
            if (sheet && nativeTerrain) nativeTerrain.heightmapPixelError = originalError;
            if (sheet) Destroy(sheet);
            if (surface) Destroy(surface);
            sheet = null;
            surface = null;
            if (River) Destroy(River);
            River = null;
            if (Mask) Destroy(Mask);
            Mask = null;
            Samples = null;
        }
        Texture2D weights;
        public Texture2D Blend(BiomePatch patch)
        {
            const int n = 33;
            if (!weights) weights = new Texture2D(n,n,TextureFormat.RGBA32,false,true)
                { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var pixels = new Color32[n*n];
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                Vector4 w = patch.At(i/32f,j/32f);
                pixels[i+j*n] = new Color(w.y,w.z,w.w,1);
            }
            weights.SetPixels32(pixels);
            weights.Apply(false);
            return weights;
        }
        void OnDestroy() { Release(); if (weights) Destroy(weights); }
    }
}
