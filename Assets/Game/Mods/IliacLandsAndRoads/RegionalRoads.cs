using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace IliacLandsAndRoads
{
    internal static partial class RegionalRoads
    {
        internal const byte DirtTile = 54;
        const byte PavedTile = 46;
        internal static bool VillageThroughRoads = true;
        internal static int SurfaceMode;

        static bool Pave(float rank)
        {
            return SurfaceMode >= 1 && rank >= 3 || SurfaceMode == 2 && rank >= 2;
        }

        static byte LaneTile(float rank, float distanceSquared, float radius)
        {
            return Pave(rank) && distanceSquared <= radius * radius ? PavedTile : DirtTile;
        }
        static readonly ConditionalWeakTable<DFBlock[], object> laidOut = new ConditionalWeakTable<DFBlock[], object>();
        static readonly Dictionary<int, List<Vector3[]>> regions = new Dictionary<int, List<Vector3[]>>();
        static readonly Dictionary<int, Vector3> hubs = new Dictionary<int, Vector3>();
        // Inter-region costs may reuse local roads, but never depend on which
        // neighbouring border the player happened to load first.
        static readonly HashSet<int> localEdges = new HashSet<int>();
        static readonly HashSet<int> borderRoutes = new HashSet<int>();
        static Dictionary<int, HashSet<int>> neighbors;
        static readonly Dictionary<Vector2Int, List<Vector3>> connections = new Dictionary<Vector2Int, List<Vector3>>();
        static readonly Vector2Int[] directions =
        {
            Vector2Int.left, Vector2Int.right, Vector2Int.up, Vector2Int.down,
            new Vector2Int(-1, -1), new Vector2Int(-1, 1), new Vector2Int(1, -1), new Vector2Int(1, 1),
        };

        internal static List<Vector3[]> GetRegion(int region)
        {
            var roads = GetLocalRoads(region);
            if (neighbors == null)
                FindRegionalBorders();
            if (neighbors.TryGetValue(region, out var adjacent))
                foreach (int other in adjacent)
                    ConnectRegions(region, other);
            return roads;
        }

        static List<Vector3[]> GetLocalRoads(int region)
        {
            if (regions.TryGetValue(region, out var cached))
                return cached;

            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            if (region < 0 || region >= maps.RegionCount)
                return new List<Vector3[]>();
            var data = maps.GetRegion(region);
            var places = new List<Vector3>();
            if (data.MapTable != null)
                for (int i = 0; i < data.MapTable.Length; i++)
                {
                    var location = data.MapTable[i];
                    int rank;
                    switch (location.LocationType)
                    {
                        case DFRegion.LocationTypes.TownCity: rank = 3; break;
                        case DFRegion.LocationTypes.TownHamlet:
                        case DFRegion.LocationTypes.TownVillage:
                        case DFRegion.LocationTypes.Tavern: rank = 2; break;
                        case DFRegion.LocationTypes.ReligionTemple:
                        case DFRegion.LocationTypes.ReligionCult:
                        case DFRegion.LocationTypes.Graveyard:
                        case DFRegion.LocationTypes.HomeFarms:
                        case DFRegion.LocationTypes.HomeWealthy:
                        case DFRegion.LocationTypes.HomePoor: rank = 1; break;
                        default: continue;
                    }
                    if (data.MapNames != null && i < data.MapNames.Length &&
                        string.Equals(data.MapNames[i], data.Name, StringComparison.OrdinalIgnoreCase))
                        rank = 4;
                    var point = MapsFile.LongitudeLatitudeToMapPixel(location.Longitude, location.Latitude);
                    places.Add(new Vector3(point.X, point.Y, rank));
                }

            var paths = new List<Vector3[]>();
            regions.Add(region, paths);
            if (places.Count == 0)
                return paths;
            places.Sort((a, b) => b.z.CompareTo(a.z));
            var hub = places[0];
            hubs.Add(region, hub);
            var connected = new List<Vector3> { hub };
            var junctions = new Dictionary<Vector2Int, int>();
            places.RemoveAt(0);
            places.Sort((a, b) =>
            {
                int rank = b.z.CompareTo(a.z);
                return rank != 0 ? rank : Distance(hub, a).CompareTo(Distance(hub, b));
            });
            bool added;
            do
            {
                added = false;
                for (int i = 0; i < places.Count;)
                {
                    var place = places[i];
                    var candidates = new List<Vector3>(connected);
                    candidates.Sort((a, b) => Distance(place, a).CompareTo(Distance(place, b)));
                    bool linked = false;
                    foreach (var target in candidates)
                    {
                        if (Distance(place, target) > 160f)
                            break;
                        if (Distance(place, target) == 0f)
                        {
                            linked = true;
                            break;
                        }
                        int rank = (int)Mathf.Min(3f, place.z);
                        var path = Route(ToPixel(place), ToPixel(target), rank, region, junctions: junctions);
                        if (path == null)
                            continue;
                        for (int j = 1; j < path.Length; ++j)
                            localEdges.Add(Edge(ToPixel(path[j - 1]), ToPixel(path[j])));
                        Register(path);
                        paths.Add(path);
                        foreach (var step in path)
                        {
                            var key = ToPixel(step);
                            if (!junctions.TryGetValue(key, out int existing) || existing < rank)
                                junctions[key] = rank;
                        }
                        linked = true;
                        break;
                    }
                    if (linked)
                    {
                        connected.Add(place);
                        places.RemoveAt(i);
                        added = true;
                    }
                    else
                        i++;
                }
            } while (added && places.Count > 0);

            return paths;
        }

        static Vector2Int ToPixel(Vector3 point) { return new Vector2Int((int)point.x, (int)point.y); }

        // A neighbouring edge needs only its first pixel and direction.
        static int Edge(Vector2Int a, Vector2Int b)
        {
            if(a.x>b.x || (a.x==b.x && a.y>b.y)) { var swap=a; a=b; b=swap; }
            return ((a.y*(MapsFile.MaxMapPixelX+1)+a.x)*8)+(b.x-a.x)*3+b.y-a.y+1;
        }

        static void Register(Vector3[] path)
        {
            for (int i = 1; i < path.Length; i++)
            {
                AddConnection(path[i - 1], path[i]);
                AddConnection(path[i], path[i - 1]);
            }
        }

        // Location Loader places type-1 scenery independently of the heightmap.
        // Keep placement in map coordinates, with radii in map pixels.
        internal static readonly Dictionary<int,List<Vector4>> Outcrops=new Dictionary<int,List<Vector4>>();
        internal static long OutcropStamp;
        internal static void ReadOutcrops()
        {
            var manager=DaggerfallWorkshop.Game.Utility.ModSupport.ModManager.Instance;
            var mod=manager.GetMod("World of Daggerfall");
            if(mod==null || !mod.Enabled || manager.GetMod("Location Loader")?.Enabled!=true) return;
            try
            {
                var files=new HashSet<string>(mod.AssetNames,StringComparer.OrdinalIgnoreCase);
                var sizes=new Dictionary<string,float>(StringComparer.OrdinalIgnoreCase);
                int peaks=0,rocks=0;
                foreach(string file in mod.AssetNames)
                {
                    bool rock=file.EndsWith("_rocks.csv",StringComparison.OrdinalIgnoreCase);
                    if(!rock && !file.EndsWith("_mountains.csv",StringComparison.OrdinalIgnoreCase) &&
                        !file.EndsWith("_mountains_foothills.csv",StringComparison.OrdinalIgnoreCase)) continue;
                    var asset=mod.GetAsset<TextAsset>(file);
                    if(asset==null) continue;
                    using(var input=new System.IO.StringReader(asset.text))
                    {
                        var header=input.ReadLine()?.Split(',');
                        if(header==null) continue;
                        int scale=Array.FindIndex(header,v=>v.Trim().Equals("scale",StringComparison.OrdinalIgnoreCase));
                        if(scale<8) continue;
                        string line;
                        while((line=input.ReadLine())!=null)
                        {
                            var v=line.Split(',');
                            if(v.Length<=scale || v[1]!="1" || !int.TryParse(v[4],out int x) || !int.TryParse(v[5],out int y) ||
                                !int.TryParse(v[6],out int u) || !int.TryParse(v[7],out int w) ||
                                !float.TryParse(v[scale],System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out float factor) ||
                                !(factor>0 && factor<=5) || x<0 || y<0 || x>=1000 || y>=500) continue;
                            string name=v[2];
                            if(!sizes.TryGetValue(name,out float radius))
                            {
                                string path=name+".txt";
                                if(!files.Contains(path)) continue;
                                var xml=mod.GetAsset<TextAsset>(path)?.text;
                                if(string.IsNullOrEmpty(xml)) continue;
                                int Dim(string tag)
                                {
                                    int first=xml.IndexOf("<"+tag+">",StringComparison.Ordinal);
                                    if(first<0) return 0;
                                    first+=tag.Length+2;
                                    int last=xml.IndexOf("</"+tag+">",first,StringComparison.Ordinal);
                                    return last>first && int.TryParse(xml.Substring(first,last-first),out int value) ? value : 0;
                                }
                                radius=Mathf.Max(Dim("width"),Dim("height"))/256f;
                                sizes[name]=radius;
                            }
                            if(radius<=0) continue;
                            float r=radius*factor;
                            var p=new Vector4(x+u/128f,y-w/128f,r,rock ? 0 : r*.84f);
                            int key=y*1024+x;
                            if(!Outcrops.TryGetValue(key,out var list)) Outcrops[key]=list=new List<Vector4>();
                            list.Add(p);
                            if(rock) rocks++;
                            else
                            {
                                peaks++;
                                OutcropStamp=unchecked(OutcropStamp*1000003+key*16384+u*128+w+(long)(r*100000));
                            }
                        }
                    }
                }
                Debug.Log($"[Lands] WoD scenery: {peaks} mountains and foothills, {rocks} rocks");
            }
            catch(Exception e)
            {
                Outcrops.Clear(); OutcropStamp=0;
                Debug.LogWarning("[Lands] WoD scenery unavailable: "+e.Message);
            }
        }

        // Soft costs retain a way through a pass where neighbouring footprints overlap.
        static readonly Dictionary<int,List<Vector4>> nearbyPeaks=new Dictionary<int,List<Vector4>>();
        static readonly Dictionary<int,int> peakCosts=new Dictionary<int,int>();
        internal static void IndexPeaks()
        {
            foreach(var group in Outcrops.Values)
            foreach(var p in group)
            {
                if(p.w<=0) continue;
                int r=Mathf.CeilToInt(p.z);
                for(int y=(int)p.y-r;y<=(int)p.y+r+1;y++)
                for(int x=(int)p.x-r;x<=(int)p.x+r;x++)
                {
                    float d=Mathf.Sqrt((x+.5f-p.x)*(x+.5f-p.x)+(y-.5f-p.y)*(y-.5f-p.y));
                    if(d>=p.z+.4f) continue;
                    int key=y*1024+x;
                    if(!nearbyPeaks.TryGetValue(key,out var local)) nearbyPeaks[key]=local=new List<Vector4>();
                    local.Add(p);
                    peakCosts.TryGetValue(key,out int cost);
                    peakCosts[key]=Math.Max(cost,Mathf.RoundToInt(300*(1-d/(p.z+.4f))));
                }
            }
        }

        static void AvoidRocks(Vector2Int point,ref RoadCurve curve)
        {
            int key=point.y*1024+point.x;
            Outcrops.TryGetValue(key,out var group);
            nearbyPeaks.TryGetValue(key,out var mountains);
            if(group==null && mountains==null) return;
            var origin=new Vector2(point.x,point.y);
            var axis=new Vector2(-curve.Span.y,curve.Span.x).normalized;
            var best=curve.Bend;
            float score=float.MaxValue;
            for(int i=0;i<9;i++)
            {
                var test=curve;
                test.Bend+=axis*((i+1)/2*(i%2==0 ? 14 : -14));
                float cost=i*.03f;
                for(int j=1;j<16;j++)
                {
                    var q=test.At(j/16f);
                    if(q.x<0 || q.x>128 || q.y<0 || q.y>128) { cost+=1000; break; }
                    var pos=origin+new Vector2(q.x,-q.y)/128f;
                    if(mountains!=null)
                        foreach(var p in mountains)
                            cost+=Mathf.Max(0,p.z+.02f-Vector2.Distance(pos,p))*16;
                    if(group==null) continue;
                    foreach(var p in group)
                    {
                        if(p.w>0) continue;
                        float overlap=p.z+(curve.Radius+1)/128f-Vector2.Distance(pos,p);
                        if(overlap>0) cost+=overlap*128;
                    }
                }
                if(cost<score) { score=cost; best=test.Bend; }
                if(score==0) break;
            }
            curve.Bend=best;
        }

        static int FirstLandHeight()
        {
            var sampler=DaggerfallUnity.Instance.TerrainSampler;
            return sampler.GetType().FullName=="Monobelisk.InterestingTerrainSampler"
                ? Mathf.FloorToInt(sampler.OceanElevation/sampler.MeanTerrainHeightScale)+1 : 4;
        }

        static void FindRegionalBorders()
        {
            var reader = DaggerfallUnity.Instance.ContentReader;
            var maps = reader.MapFileReader;
            var woods = reader.WoodsFileReader;
            int firstLand=FirstLandHeight();
            neighbors = new Dictionary<int, HashSet<int>>();
            for (int y = 0; y < MapsFile.MaxMapPixelY; y++)
            for (int x = 0; x < MapsFile.MaxMapPixelX; x++)
            {
                int region = maps.GetPoliticIndex(x, y) - 128;
                if (region < 0 || region >= maps.RegionCount || woods.GetHeightMapValue(x, y) < firstLand)
                    continue;
                AddBorder(region, x + 1, y);
                AddBorder(region, x, y + 1);
            }
            void AddBorder(int region, int x, int y)
            {
                int other = maps.GetPoliticIndex(x, y) - 128;
                if (other == region || other < 0 || other >= maps.RegionCount || woods.GetHeightMapValue(x, y) < firstLand)
                    return;
                if (!neighbors.TryGetValue(region, out var first))
                    neighbors[region] = first = new HashSet<int>();
                if (!neighbors.TryGetValue(other, out var second))
                    neighbors[other] = second = new HashSet<int>();
                first.Add(other);
                second.Add(region);
            }
        }

        static void ConnectRegions(int a, int b)
        {
            int first = Math.Min(a, b), second = Math.Max(a, b);
            if (!borderRoutes.Add(first * 128 + second))
                return;
            var firstRoads = GetLocalRoads(first);
            var secondRoads = GetLocalRoads(second);
            if (!hubs.TryGetValue(first, out var start) || !hubs.TryGetValue(second, out var end))
                return;
            var path = Route(ToPixel(start), ToPixel(end), 3, first, second);
            if (path == null)
                return;
            Register(path);
            firstRoads.Add(path);
            secondRoads.Add(path);
        }

        static float Distance(Vector3 a, Vector3 b)
        {
            return Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Abs(a.y - b.y));
        }

        // Searches run serially on the main thread. Reuse the frontier
        // and preserve the original score/index/cost tie order exactly.
        sealed class RoadQueue
        {
            (int score,int index,int cost)[] items=new (int,int,int)[512];
            public int Count;
            static bool Before((int score,int index,int cost) a,(int score,int index,int cost) b)
            {
                return a.score!=b.score ? a.score<b.score :
                    a.index!=b.index ? a.index<b.index : a.cost<b.cost;
            }
            public void Add((int score,int index,int cost) item)
            {
                if(Count==items.Length) Array.Resize(ref items,Count*2);
                int i=Count++;
                while(i>0 && Before(item,items[(i-1)/2]))
                {
                    items[i]=items[(i-1)/2];
                    i=(i-1)/2;
                }
                items[i]=item;
            }
            public (int score,int index,int cost) Pop()
            {
                var min=items[0];
                var tail=items[--Count];
                int i=0;
                while(i*2+1<Count)
                {
                    int child=i*2+1;
                    if(child+1<Count && Before(items[child+1],items[child])) child++;
                    if(!Before(items[child],tail)) break;
                    items[i]=items[child];
                    i=child;
                }
                items[i]=tail;
                return min;
            }
        }
        static readonly RoadQueue frontier=new RoadQueue();
        static int[] distances=Array.Empty<int>(), predecessors=Array.Empty<int>();

        static Vector3[] Route(Vector2Int start, Vector2Int end, int rank, int region, int otherRegion = -1,
            Dictionary<Vector2Int, int> junctions = null)
        {
            if (start == end)
                return null;
            var woods = DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            int firstLand=FirstLandHeight();
            int margin = otherRegion < 0 ? 20 : 48;
            int minX = Mathf.Max(0, Mathf.Min(start.x, end.x) - margin);
            int maxX = Mathf.Min(MapsFile.MaxMapPixelX, Mathf.Max(start.x, end.x) + margin);
            int minY = Mathf.Max(0, Mathf.Min(start.y, end.y) - margin);
            int maxY = Mathf.Min(MapsFile.MaxMapPixelY, Mathf.Max(start.y, end.y) + margin);
            int width = maxX - minX + 1, height = maxY - minY + 1;
            int Index(Vector2Int p) { return (p.y - minY) * width + p.x - minX; }
            Vector2Int Point(int i) { return new Vector2Int(i % width + minX, i / width + minY); }
            int Elevation(Vector2Int p) { return woods.GetHeightMapValue(p.x, p.y); }
            int target = Index(end), source = Index(start);
            int cells=width*height;
            if(distances.Length<cells)
            {
                int capacity=Math.Max(cells,Math.Max(4096,distances.Length*2));
                distances=new int[capacity];
                predecessors=new int[capacity];
            }
            else Array.Clear(distances,0,cells);
            var cost=distances;
            var parents=predecessors;
            frontier.Count=0;
            cost[source] = 1;
            frontier.Add((1, source, 1));
            while (frontier.Count > 0)
            {
                var item = frontier.Pop();
                if (item.cost != cost[item.index])
                    continue;
                var point = Point(item.index);
                bool joinsExisting = item.index != source && junctions != null &&
                    junctions.TryGetValue(point, out int joinedRank) && joinedRank >= Mathf.Min(rank, 2);
                if (item.index == target || joinsExisting)
                {
                    var path = new List<Vector3>();
                    for (int i = item.index; ; i = parents[i])
                    {
                        var p = Point(i);
                        path.Add(new Vector3(p.x, p.y, rank));
                        if (i == source)
                            return path.ToArray();
                    }
                }
                int elevation = Elevation(point);
                Vector2Int incoming = item.index==source ? default : point-Point(parents[item.index]);
                foreach (var direction in directions)
                {
                    var next = point + direction;
                    if (next.x < minX || next.x > maxX || next.y < minY || next.y > maxY)
                        continue;
                    int nextElevation = Elevation(next);
                    int nextRegion = maps.GetPoliticIndex(next.x, next.y) - 128;
                    if (next != end && (nextElevation < firstLand || (nextRegion != region && (otherRegion < 0 || nextRegion != otherRegion))))
                        continue;
                    bool diagonal = direction.x != 0 && direction.y != 0;
                    if (diagonal && (Elevation(point + new Vector2Int(direction.x, 0)) < firstLand ||
                        Elevation(point + new Vector2Int(0, direction.y)) < firstLand))
                        continue;
                    int run = diagonal ? 14 : 10;
                    int grade = Mathf.Abs(nextElevation - elevation);
                    int climb = grade * (rank + grade) * (rank == 3 ? 21 : 13) * 10 / run;
                    bool reuse = otherRegion >= 0 && localEdges.Contains(Edge(point, next));
                    int total = item.cost + (reuse ? run / 3 + climb / 3 : run + climb);
                    if (item.index != source && !reuse)
                    {
                        int dot = incoming.x * direction.x + incoming.y * direction.y;
                        total += dot < 0 ? 90 : dot == 0 ? 42 : incoming != direction ? 3 : 0;
                    }
                    if(peakCosts.Count>0 && peakCosts.TryGetValue(next.y*1024+next.x,out int obstacle)) total+=obstacle;
                    int index = Index(next);
                    if (cost[index] != 0 && total >= cost[index])
                        continue;
                    cost[index] = total;
                    parents[index] = item.index;
                    int estimate = otherRegion >= 0 ? 3 * Mathf.Max(Mathf.Abs(end.x - next.x), Mathf.Abs(end.y - next.y)) :
                        junctions != null && junctions.Count > 0 ? 0 :
                        10 * Mathf.Max(Mathf.Abs(end.x - next.x), Mathf.Abs(end.y - next.y));
                    frontier.Add((total + estimate, index, total));
                }
            }
            return null;
        }

        static void AddConnection(Vector3 point, Vector3 neighbor)
        {
            var pixel = new Vector2Int((int)point.x, (int)point.y);
            if (!connections.TryGetValue(pixel, out var links))
                connections.Add(pixel, links = new List<Vector3>());
            var link = new Vector3(neighbor.x - point.x, point.y - neighbor.y, point.z);
            int existing = links.FindIndex(other => other.x == link.x && other.y == link.y);
            if (existing >= 0)
            {
                if (links[existing].z >= link.z)
                    return;
                links.RemoveAt(existing);
            }
            int position = links.FindIndex(other => other.z < link.z);
            links.Insert(position < 0 ? links.Count : position, link);
        }

        internal static bool IsRoadSettlement(DFLocation location)
        {
            var type = location.MapTableData.LocationType;
            return type == DFRegion.LocationTypes.TownHamlet || type == DFRegion.LocationTypes.TownVillage ||
                type == DFRegion.LocationTypes.HomeFarms || type == DFRegion.LocationTypes.HomeWealthy ||
                type == DFRegion.LocationTypes.HomePoor;
        }

        // The two chunks on either side of a diagonal share its shoulders.
        static List<Vector3> CornerLinks(Vector2Int p)
        {
            var result = new List<Vector3>();
            for (int sx = -1; sx <= 1; sx += 2)
            for (int sy = -1; sy <= 1; sy += 2)
            {
                if (!connections.TryGetValue(p + new Vector2Int(sx,0), out var adjacent)) continue;
                foreach (var link in adjacent)
                    if (link.x == -sx && link.y == sy)
                        result.Add(new Vector3(sx, sy, link.z));
            }
            return result;
        }

        static float LaneRadius(float rank) { return rank == 3 ? 1.65f : rank == 2 ? 1.12f : .90f; }

        static RoadCurve MakeCurve(Vector2Int point, List<Vector3> links, Vector3 link,
            Vector2 start, Vector2 end, Vector2 center, bool open)
        {
            float radius = LaneRadius(link.z);
            Vector2 control = (start + end) * 0.5f;
            if (open && links.Count == 2)
                control = Vector2.Lerp(center, end, 0.64f);
            else if (open && links.Count > 2)
            {
                Vector2 axis = (end - center).normalized;
                float skew = Mathf.PerlinNoise(point.x * 0.73f, point.y * 0.73f) - 0.5f;
                control += new Vector2(-axis.y, axis.x) * (skew * 24f + link.x * 5f - link.y * 4f);
            }
            var curve=new RoadCurve
            {
                Start = start,
                Span = end - start,
                Bend = control * 2f - start - end,
                Radius = radius,
                Phase = Mathf.PerlinNoise(point.x * 0.13f, point.y * 0.13f) * 6.28f,
            };
            if(open && Outcrops.Count>0) AvoidRocks(point,ref curve);
            return curve;
        }

        // Export paired endpoints in Horizon map coordinates. Local +Y points north.
        internal static void ExportRoads(int cx, int cy, int radius, List<Vector4> segments)
        {
            var reader = DaggerfallUnity.Instance.ContentReader;
            var maps = reader.MapFileReader;
            var seen = new HashSet<int>();
            int size = MapsFile.WorldMapTileDim;
            var center = Vector2.one * (size * 0.5f);
            for (int y = Math.Max(cy-radius, MapsFile.MinMapPixelY); y <= Math.Min(cy+radius, MapsFile.MaxMapPixelY-1); y++)
            for (int x = Math.Max(cx-radius, MapsFile.MinMapPixelX); x <= Math.Min(cx+radius, MapsFile.MaxMapPixelX-1); x++)
            {
                int region = maps.GetPoliticIndex(x, y) - 128;
                if (region >= 0 && region < maps.RegionCount && seen.Add(region))
                    GetRegion(region);
            }
            for (int y = cy-radius; y <= cy+radius; y++)
            for (int x = cx-radius; x <= cx+radius; x++)
            {
                var point = new Vector2Int(x, y);
                if (!connections.TryGetValue(point, out var links))
                    continue;
                bool open = !reader.HasLocation(x, y, out var summary);
                Rect village = default;
                if (!open && !VillageThroughRoads)
                {
                    var site = maps.GetLocation(summary.RegionIndex, summary.MapIndex);
                    if (IsRoadSettlement(site)) village = ProtectedSite(site);
                }
                Vector2 hub = center;
                if (open && links.Count == 2)
                    hub += ((Vector2)links[0] + (Vector2)links[1]) * (size * 0.16f);
                foreach (var link in links)
                {
                    Vector2 end = center + (Vector2)link * (size * 0.5f);
                    if (village.width > 0)
                    {
                        // Stop at the near side of the bypass, even for offset hamlets.
                        Vector2 origin = village.center;
                        Vector2 delta = end - origin;
                        float t = Mathf.Min((village.width*.5f+4f)/Mathf.Max(.001f,Mathf.Abs(delta.x)),
                            (village.height*.5f+4f)/Mathf.Max(.001f,Mathf.Abs(delta.y)));
                        hub = Vector2.Lerp(origin,end,t);
                    }
                    var curve = MakeCurve(point, links, link, hub, end, center, open);
                    Vector4 last = new Vector4(x + hub.x / size, y - hub.y / size, curve.Radius / size, Pave(link.z) ? 1f : 0f);
                    for (int step = 1; step <= 6; step++)
                    {
                        Vector2 pos = curve.At(step / 6f);
                        segments.Add(last);
                        last = new Vector4(x + pos.x / size, y - pos.y / size, curve.Radius / size, Pave(link.z) ? 1f : 0f);
                        segments.Add(last);
                    }
                }
            }
        }

        internal static JobHandle Paint(ref MapPixelData pixel, DFBlock[] blocks, DFLocation location,
            ITerrainSampler sampler, JobHandle dependencies, byte[] terrainLookup, out NativeArray<byte> edges)
        {
            edges = default(NativeArray<byte>);
            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            var point = new Vector2Int(pixel.mapPixelX, pixel.mapPixelY);
            int region = maps.GetPoliticIndex(point.x, point.y) - 128;
            if (region >= 0 && region < maps.RegionCount)
                GetRegion(region);

            var corners = CornerLinks(point);
            if (!connections.TryGetValue(point, out var links))
            {
                if (corners.Count == 0) return dependencies;
                links = new List<Vector3>();
            }
            int size = MapsFile.WorldMapTileDim;
            var center = Vector2.one * size * 0.5f;
            Rect protectedArea = !pixel.hasLocation ? new Rect() :
                NeedsLoop(location) ? pixel.locationRect : ProtectedSite(location);
            var gates = new List<Vector2>();
            var gateClearance = new HashSet<int>();
            bool throughSettlement = VillageThroughRoads && blocks != null && IsRoadSettlement(location);
            if (pixel.hasLocation && !VillageThroughRoads && IsRoadSettlement(location))
                protectedArea = ProtectedSite(location);
            var surface = new RoadSurface();
            surfaces[point] = surface;
            foreach (var corner in corners)
            {
                var tip = center + (Vector2)corner * (size * .5f);
                float radius = LaneRadius(corner.z);
                for (int j = 0; j < 5; j++)
                for (int i = 0; i < 5; i++)
                {
                    int x = corner.x < 0 ? i : size-1-i, y = corner.y < 0 ? j : size-1-j;
                    int index = JobA.Idx(x,y,size);
                    if (pixel.tilemapData[index] != 0) continue;
                    float dist = (i+j+1)*.70710678f;
                    if (dist <= radius + .25f)
                    {
                        surface.Mark(index);
                        pixel.tilemapData[index] = LaneTile(corner.z, dist*dist, radius);
                    }
                }
                surface.StampCorner(tip, corner, radius, Pave(corner.z));
            }
            if (links.Count == 0) return dependencies;
            if (blocks != null)
            {
                for (int i = 0; i < size * size; ++i)
                {
                    int tile = pixel.tilemapData[i] & 63;
                    if (tile == 46 || tile == 47 || tile == 55)
                        surface.Mark(i);
                }
            }
            if (throughSettlement)
            {
                PaintSettlementStreets(pixel.tilemapData, location, blocks, links, center, size, terrainLookup, surface);
                return dependencies;
            }
            if (blocks != null)
            {
                var origin = TerrainHelper.GetLocationTerrainTileOrigin(location);
                int width = location.Exterior.ExteriorData.Width;
                float tileSize = BlocksFile.RMBDimension / RMBLayout.RMBTilesPerBlock;
                foreach (var gate in CityPerimeter.ReadGates(blocks, width))
                    gates.Add(new Vector2(origin.X + gate.x / tileSize, origin.Y + RMBLayout.RMBTilesPerBlock - gate.y / tileSize));
                foreach (var gate in gates)
                for (int y = Mathf.Max(0, Mathf.FloorToInt(gate.y) - 7); y <= Mathf.Min(size - 1, Mathf.CeilToInt(gate.y) + 7); y++)
                for (int x = Mathf.Max(0, Mathf.FloorToInt(gate.x) - 7); x <= Mathf.Min(size - 1, Mathf.CeilToInt(gate.x) + 7); x++)
                {
                    if ((new Vector2(x, y) - gate).sqrMagnitude >= 64f)
                        continue;
                    int localX = x - origin.X, localY = y - origin.Y;
                    int tileCount = RMBLayout.RMBTilesPerBlock;
                    if (localX >= 0 && localY >= 0 && localX < width * tileCount && localY < blocks.Length / width * tileCount)
                    {
                        var mask = blocks[localY / tileCount * width + localX / tileCount].RmbBlock.FldHeader.AutoMapData;
                        if (mask == null || mask.Length != 4096)
                            continue;
                        int mx = (localX % tileCount) * 4, my = (tileCount - 1 - localY % tileCount) * 4;
                        bool occupied = false;
                        for (int py = 0; py < 4 && !occupied; py++)
                        for (int px = 0; px < 4; px++)
                            occupied |= mask[(my + py) * 64 + mx + px] != 0;
                        if (occupied && (new Vector2(x, y) - gate).sqrMagnitude > 2.25f)
                            continue;
                    }
                    gateClearance.Add(JobA.Idx(x, y, size));
                }
            }
            var curves = new NativeArray<RoadCurve>(links.Count, Allocator.TempJob);
            var dirtEdges = new Dictionary<int, int>();
            int curveIndex = 0;
            // Both halves of a bend share a tangent. Keep the original exits on
            // the chunk border so neighbouring chunks can load independently.
            Vector2 hub = center;
            bool open = gates.Count == 0 && (!pixel.hasLocation || protectedArea.width <= 0);
            if (open && links.Count == 2)
            {
                Vector2 sum = (Vector2)links[0] + (Vector2)links[1];
                hub += sum * (size * 0.16f);
            }
            foreach (var link in links)
            {
                var end = center + new Vector2(link.x, link.y) * size * 0.5f;
                var start = hub;
                if (pixel.hasLocation && !VillageThroughRoads && IsRoadSettlement(location))
                    start = protectedArea.center;
                float nearest = float.MaxValue;
                foreach (var gate in gates)
                {
                    float candidate = (gate - end).sqrMagnitude;
                    if (candidate < nearest)
                    {
                        nearest = candidate;
                        start = gate;
                    }
                }
                var road = MakeCurve(point, links, link, start, end, center, open);
                float radius = road.Radius;
                Vector2 control = (road.Bend + start + end) * 0.5f;
                curves[curveIndex++] = road;
                float shoulder = Pave(link.z) ? .65f : .28f;
                var low = Vector2.Min(control, Vector2.Min(start, end)) - Vector2.one * (radius + shoulder + 5f);
                var high = Vector2.Max(control, Vector2.Max(start, end)) + Vector2.one * (radius + shoulder + 5f);
                for (int y = Mathf.Max(0, Mathf.FloorToInt(low.y)); y <= Mathf.Min(size - 1, Mathf.CeilToInt(high.y)); y++)
                for (int x = Mathf.Max(0, Mathf.FloorToInt(low.x)); x <= Mathf.Min(size - 1, Mathf.CeilToInt(high.x)); x++)
                {
                    var current = new Vector2(x + 0.5f, y + 0.5f);
                    float t = road.Progress(current);
                    float edge = radius + 0.22f * Mathf.Sin(t * Mathf.PI) * Mathf.Sin(t * 25f + road.Phase);
                    float distance = (current - road.At(t)).sqrMagnitude;
                    float outerRadius = edge + shoulder;
                    if (distance > (outerRadius + 0.75f) * (outerRadius + 0.75f))
                        continue;
                    int index = JobA.Idx(x, y, size);
                    int old = pixel.tilemapData[index] & 0x3f;
                    bool gateApproach = gateClearance.Contains(index);
                    if ((pixel.tilemapData[index] != 0 && !(gateApproach && (old == 1 || old == 2)) &&
                        old != DirtTile) ||
                        (pixel.hasLocation && protectedArea.Contains(current) && !gateApproach))
                        continue;
                    int cover = 0;
                    for (int corner = 0; corner < 4; corner++)
                    {
                        var sample = new Vector2(x + (corner & 1), y + (corner >> 1));
                        float progress = road.Progress(sample);
                        float reach = radius + shoulder + 0.22f * Mathf.Sin(progress * Mathf.PI) *
                            Mathf.Sin(progress * 25f + road.Phase);
                        // Sample the same world coordinate on both sides of each tile edge.
                        reach += 0.25f * (Mathf.PerlinNoise(point.x * size * 0.17f + sample.x * 0.17f,
                            -point.y * size * 0.17f + sample.y * 0.17f) - 0.5f);
                        float gap = (sample - road.At(progress)).magnitude;
                        surface.Stamp((int)sample.x, (int)sample.y, reach - shoulder - gap, Pave(link.z));
                        if (gap <= reach)
                            cover |= 1 << corner;
                    }

                    if (cover != 0)
                    {
                        int previous;
                        dirtEdges.TryGetValue(index, out previous);
                        dirtEdges[index] = previous | cover;
                    }
                    if (distance > outerRadius * outerRadius)
                        continue;
                    surface.Mark(index);
                    // Keep the outside transition on soil. Later road branches
                    // cannot overwrite this paved core with their dirt shoulders.
                    pixel.tilemapData[index] = LaneTile(link.z, distance, radius);
                }
            }
            edges = new NativeArray<byte>(size * size, Allocator.TempJob);
            pixel.nativeArrayList.Add(edges);
            foreach (var edge in dirtEdges)
            {
                // Include transition tiles at least half covered by road.
                if ((edge.Value & (edge.Value - 1)) != 0)
                    surface.Mark(edge.Key);
                if (pixel.tilemapData[edge.Key] == 0)
                    edges[edge.Key] = (byte)edge.Value;
                else if (pixel.tilemapData[edge.Key] == DirtTile)
                    pixel.tilemapData[edge.Key] = edge.Value == 15 ? DirtTile : terrainLookup[16 + edge.Value];
            }
            int dimension = sampler.HeightmapDimension;
            var original = new NativeArray<float>(dimension * dimension, Allocator.TempJob);
            pixel.nativeArrayList.Add(original);
            pixel.nativeArrayList.Add(curves);
            var snapshot = new CopyHeights { Source = pixel.heightmapData, Snapshot = original }
                .Schedule(original.Length, 64, dependencies);
            return new LevelRoads
            {
                Original = original,
                Heights = pixel.heightmapData,
                Curves = curves,
                Dimension = dimension,
                Location = protectedArea,
                Beach = sampler.BeachElevation / sampler.MaxTerrainHeight,
                MaxEarthwork = 48f / sampler.MaxTerrainHeight,
            }.Schedule(original.Length, 64, snapshot);
        }

        static void PaintSettlementStreets(NativeArray<byte> tiles, DFLocation location, DFBlock[] blocks,
            List<Vector3> links, Vector2 center, int size, byte[] terrainLookup, RoadSurface roadSurface)
        {
            int width = location.Exterior.ExteriorData.Width;
            int blockSize = RMBLayout.RMBTilesPerBlock;
            var origin = TerrainHelper.GetLocationTerrainTileOrigin(location);
            laidOut.GetValue(blocks, key =>
            {
                MoveRoadsideHouses(key, width, new Vector2(origin.X, origin.Y), links, center, size);
                return new object();
            });
            var blocked = new bool[size * size];
            var road = new HashSet<int>();
            for (int i = 0; i < blocks.Length; i++)
            {
                var mask = blocks[i].RmbBlock.FldHeader.AutoMapData;
                for (int y = 0; y < blockSize; y++)
                for (int x = 0; x < blockSize; x++)
                {
                    int worldX = origin.X + i % width * blockSize + x;
                    int worldY = origin.Y + i / width * blockSize + blockSize - 1 - y;
                    if (worldX < 0 || worldY < 0 || worldX >= size || worldY >= size)
                        continue;
                    int slot = JobA.Idx(worldX, worldY, size);
                    if (mask == null || mask.Length != 4096)
                    {
                        blocked[slot] = true;
                        continue;
                    }
                    for (int py = 0; py < 4; py++)
                    for (int px = 0; px < 4; px++)
                        blocked[slot] |= mask[(y * 4 + py) * 64 + x * 4 + px] != 0;
                }
            }

            var parent = new int[blocked.Length];
            var queue = new Queue<int>();
            void Flood(int seed)
            {
                for (int i = 0; i < parent.Length; i++) parent[i] = -1;
                parent[seed] = seed;
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int current = queue.Dequeue();
                    var point = new Vector2Int(JobA.Row(current, size), JobA.Col(current, size));
                    for (int i = 0; i < directions.Length; i++)
                    {
                        var step = point + directions[i];
                        if (step.x < 0 || step.y < 0 || step.x >= size || step.y >= size)
                            continue;
                        if (i >= 4 && (blocked[current + directions[i].x] || blocked[current + directions[i].y * size] ||
                            tiles[current + directions[i].x] == byte.MaxValue || tiles[current + directions[i].y * size] == byte.MaxValue)) continue;
                        int next = JobA.Idx(step.x, step.y, size);
                        if (parent[next] >= 0 || blocked[next] || tiles[next] == byte.MaxValue)
                            continue;
                        parent[next] = current;
                        queue.Enqueue(next);
                    }
                }
            }

            // A courtyard near the centre may be completely enclosed.
            // Only choose a hub in the component reachable from an approach.
            Vector2 entry = center + (Vector2)links[0] * (size * .5f);
            int seedCell = JobA.Idx(Mathf.Clamp((int)entry.x, 0, size-1), Mathf.Clamp((int)entry.y, 0, size-1), size);
            if (blocked[seedCell] || tiles[seedCell] == byte.MaxValue)
            {
                seedCell = 0;
                while (seedCell < size && (blocked[seedCell] || tiles[seedCell] == byte.MaxValue)) seedCell++;
                if (seedCell == size) return;
            }
            Flood(seedCell);
            int hub = -1;
            float distance = float.MaxValue;
            for (int i = 0; i < parent.Length; i++)
            {
                if (parent[i] < 0)
                    continue;
                var cell = new Vector2(JobA.Row(i, size), JobA.Col(i, size)) + Vector2.one * 0.5f;
                float candidate = (cell - center).sqrMagnitude;
                int surface = tiles[i] & 63;
                if (surface == 46 || surface == 47 || surface == 55 || surface == 54 || surface == 1)
                    candidate *= 0.55f;
                if (candidate < distance)
                {
                    distance = candidate;
                    hub = i;
                }
            }
            if (hub < 0)
                return;
            Flood(hub);
            foreach (var link in links)
            {
                var end = center + new Vector2(link.x, link.y) * size * 0.5f;
                int slot = JobA.Idx(Mathf.Clamp(Mathf.FloorToInt(end.x), 0, size - 1),
                    Mathf.Clamp(Mathf.FloorToInt(end.y), 0, size - 1), size);
                if (parent[slot] < 0)
                {
                    int x = JobA.Row(slot, size), y = JobA.Col(slot, size);
                    for (int offset = -1; offset <= 1; offset += 2)
                    {
                        int alternateX = x + (link.x == 0 ? offset : 0);
                        int alternateY = y + (link.y == 0 ? offset : 0);
                        if (alternateX < 0 || alternateY < 0 || alternateX >= size || alternateY >= size)
                            continue;
                        int alternate = JobA.Idx(alternateX, alternateY, size);
                        if (parent[alternate] >= 0)
                        {
                            slot = alternate;
                            break;
                        }
                    }
                }
                if (parent[slot] < 0)
                    continue;
                // Match the incoming strip at the map-pixel boundary before turning
                // towards the village centre.
                Vector2 inward = (center - end).normalized;
                float seamWidth = LaneRadius(link.z) + (Pave(link.z) ? .65f : .28f);
                int entryX = JobA.Row(slot, size), entryY = JobA.Col(slot, size);
                for (int y = Mathf.Max(0, entryY - 5); y <= Mathf.Min(size - 1, entryY + 5); y++)
                for (int x = Mathf.Max(0, entryX - 5); x <= Mathf.Min(size - 1, entryX + 5); x++)
                {
                    var offset = new Vector2(x + 0.5f, y + 0.5f) - end;
                    float along = Vector2.Dot(offset, inward);
                    int lane = JobA.Idx(x, y, size);
                    if (along < 0f || along > 4f || (offset - inward * along).sqrMagnitude > seamWidth * seamWidth ||
                        blocked[lane] || tiles[lane] == byte.MaxValue)
                        continue;
                    if (tiles[lane] != PavedTile)
                        tiles[lane] = LaneTile(link.z, (offset - inward * along).sqrMagnitude,
                            LaneRadius(link.z));
                    road.Add(lane);
                }
                for (int cell = slot; ; cell = parent[cell])
                {
                    int radius = link.z == 3 ? 2 : link.z == 2 ? 1 : 0;
                    int x = JobA.Row(cell, size), y = JobA.Col(cell, size);
                    for (int dy = -radius; dy <= radius; dy++)
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (dx * dx + dy * dy > radius * radius ||
                            x + dx < 0 || x + dx >= size || y + dy < 0 || y + dy >= size)
                            continue;
                        int lane = JobA.Idx(x + dx, y + dy, size);
                        if (!blocked[lane] && tiles[lane] != byte.MaxValue)
                        {
                            if (tiles[lane] != PavedTile)
                                tiles[lane] = LaneTile(link.z, dx * dx + dy * dy, link.z == 3 ? 1.65f : radius);
                            road.Add(lane);
                        }
                    }
                    if (cell == hub)
                        break;
                    // Round tight street bends with a short diagonal across the inside.
                    int mid = parent[cell], last = parent[mid];
                    int inside = cell + last - mid;
                    if (inside >= 0 && inside < tiles.Length && !blocked[inside] && tiles[inside] != byte.MaxValue &&
                        Mathf.Abs(last % size - x) == 1 && Mathf.Abs(last / size - y) == 1)
                    {
                        road.Add(inside);
                        if (tiles[inside] != PavedTile) tiles[inside] = LaneTile(link.z, 0, 1);
                    }
                }
            }
            foreach (int lane in road)
            {
                roadSurface.Mark(lane);
                roadSurface.StampCell(lane, tiles[lane] == PavedTile);
                int x = JobA.Row(lane, size), y = JobA.Col(lane, size);
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int column = x + dx, row = y + dy;
                    if (column <= 0 || column >= size - 1 || row <= 0 || row >= size - 1)
                        continue;
                    int tile = JobA.Idx(column, row, size);
                    if (blocked[tile] || (tiles[tile] & 63) != 2)
                        continue;
                    int mask = 0;
                    for (int corner = 0; corner < 4; corner++)
                    {
                        int cornerX = column + (corner & 1), cornerY = row + (corner >> 1);
                        for (int sy = -1; sy <= 0; sy++)
                        for (int sx = -1; sx <= 0; sx++)
                            if (road.Contains(JobA.Idx(cornerX + sx, cornerY + sy, size)))
                                mask |= 1 << corner;
                    }
                    if (mask != 0)
                        tiles[tile] = mask == 15 ? DirtTile : terrainLookup[16 + mask];
                }
            }
        }

        static void MoveRoadsideHouses(DFBlock[] blocks, int width, Vector2 origin, List<Vector3> links,
            Vector2 center, int size)
        {
            const int pixels = 64;
            int side = RMBLayout.RMBTilesPerBlock;
            float units = BlocksFile.RMBDimension / (float)pixels;
            for (int i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i];
                var original = block.RmbBlock.FldHeader.AutoMapData;
                var records = block.RmbBlock.SubRecords;
                var buildings = block.RmbBlock.FldHeader.BuildingDataList;
                if (original == null || original.Length != pixels * pixels || records == null || buildings == null)
                    continue;
                var mask = (byte[])original.Clone();
                var moved = (DFBlock.RmbSubRecord[])records.Clone();
                Vector2 blockOrigin = origin + new Vector2(i % width * side, i / width * side + side);
                bool InRoad(int x, int y)
                {
                    var point = blockOrigin + new Vector2((x + 0.5f) * side / pixels, -(y + 0.5f) * side / pixels);
                    foreach (var link in links)
                    {
                        var span = new Vector2(link.x, link.y) * size * 0.5f;
                        if (span.sqrMagnitude == 0f)
                            continue;
                        float t = Mathf.Clamp01(Vector2.Dot(point - center, span) / span.sqrMagnitude);
                        float clearance = link.z == 3 ? 3f : link.z == 2 ? 2f : 1.5f;
                        if ((point - center - span * t).sqrMagnitude <= clearance * clearance)
                            return true;
                    }
                    return false;
                }

                var seen = new bool[mask.Length];
                var movedOwners = new HashSet<int>();
                for (int first = 0; first < original.Length; first++)
                {
                    if (seen[first] || original[first] == 0)
                        continue;
                    var footprint = new List<int> { first };
                    seen[first] = true;
                    int minX = pixels, minY = pixels, maxX = 0, maxY = 0;
                    bool crosses = false;
                    for (int k = 0; k < footprint.Count; k++)
                    {
                        int x = footprint[k] % pixels, y = footprint[k] / pixels;
                        minX = Mathf.Min(minX, x);
                        minY = Mathf.Min(minY, y);
                        maxX = Mathf.Max(maxX, x);
                        maxY = Mathf.Max(maxY, y);
                        crosses |= InRoad(x, y);
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = x + directions[d].x, ny = y + directions[d].y;
                            if (nx < 0 || ny < 0 || nx >= pixels || ny >= pixels)
                                continue;
                            int next = ny * pixels + nx;
                            if (!seen[next] && original[next] != 0)
                            {
                                seen[next] = true;
                                footprint.Add(next);
                            }
                        }
                    }
                    if (!crosses || maxX - minX > 20 || maxY - minY > 20)
                        continue;
                    int owner = -1;
                    for (int j = 0; j < records.Length; j++)
                    {
                        float x = records[j].XPos / units, y = records[j].ZPos / units;
                        if (x < minX - 2 || x > maxX + 2 || y < minY - 2 || y > maxY + 2)
                            continue;
                        if (owner >= 0)
                        {
                            owner = -1;
                            break;
                        }
                        owner = j;
                    }
                    if (owner < 0 || owner >= buildings.Length || movedOwners.Contains(owner))
                        continue;
                    var type = buildings[owner].BuildingType;
                    if (type != DFLocation.BuildingTypes.HouseForSale &&
                        (type < DFLocation.BuildingTypes.House1 || type > DFLocation.BuildingTypes.House6))
                        continue;

                    var old = new HashSet<int>(footprint);
                    int best = int.MaxValue, shiftX = 0, shiftY = 0;
                    for (int dy = -20; dy <= 20; dy++)
                    for (int dx = -20; dx <= 20; dx++)
                    {
                        int score = dx * dx + dy * dy;
                        if (score >= best || minX + dx < 2 || minY + dy < 2 ||
                            maxX + dx >= pixels - 2 || maxY + dy >= pixels - 2)
                            continue;
                        bool fits = true;
                        var ground = block.RmbBlock.FldHeader.GroundData.GroundTiles;
                        if (ground == null)
                            continue;
                        for (int y = minY + dy - 1; fits && y <= maxY + dy + 1; y++)
                        for (int x = minX + dx - 1; fits && x <= maxX + dx + 1; x++)
                        {
                            int slot = y * pixels + x;
                            int tile = ground[x / 4, y / 4].TextureRecord;
                            fits = (mask[slot] == 0 || old.Contains(slot)) && !InRoad(x, y) &&
                                (tile == 1 || tile == 2 || tile == 3 || tile == 54);
                        }
                        if (fits)
                        {
                            best = score;
                            shiftX = dx;
                            shiftY = dy;
                        }
                    }
                    if (best == int.MaxValue)
                        continue;
                    foreach (int slot in footprint)
                        mask[slot] = 0;
                    foreach (int slot in footprint)
                        mask[slot + shiftX + shiftY * pixels] = original[slot];
                    moved[owner].XPos += Mathf.RoundToInt(shiftX * units);
                    moved[owner].ZPos += Mathf.RoundToInt(shiftY * units);
                    movedOwners.Add(owner);
                }
                block.RmbBlock.SubRecords = moved;
                block.RmbBlock.FldHeader.AutoMapData = mask;
                blocks[i] = block;
            }
        }


        struct RoadCurve
        {
            public Vector2 Start, Span, Bend;
            public float Radius, Phase;

            public float Progress(Vector2 point)
            {
                Vector2 delta = point - Start;
                float t = Mathf.Clamp01(Vector2.Dot(delta, Span) / Mathf.Max(0.01f, Span.sqrMagnitude));
                if (Bend.sqrMagnitude > 0.01f)
                {
                    for (int step = 0; step < 2; step++)
                    {
                        Vector2 tangent = Span + Bend * (1f - 2f * t);
                        Vector2 error = delta - Span * t - Bend * (t * (1f - t));
                        t = Mathf.Clamp01(t + Vector2.Dot(error, tangent) / Mathf.Max(0.01f, tangent.sqrMagnitude));
                    }
                }
                return t;
            }

            public Vector2 At(float t)
            {
                float taper = Mathf.Sin(t * Mathf.PI);
                var normal = new Vector2(-Span.y, Span.x).normalized;
                return Start + Span * t + Bend * (t * (1f - t)) +
                    normal * (Mathf.Sin(t * 3.8f + Phase) * 3f * taper * taper);
            }
        }

        struct CopyHeights : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float> Source;
            [WriteOnly] public NativeArray<float> Snapshot;
            public void Execute(int index) { Snapshot[index] = Source[index]; }
        }

        struct LevelRoads : IJobParallelFor
        {
            [ReadOnly] public NativeArray<float> Original;
            [ReadOnly] public NativeArray<RoadCurve> Curves;
            [WriteOnly] public NativeArray<float> Heights;
            public int Dimension;
            public Rect Location;
            public float Beach, MaxEarthwork;

            public void Execute(int index)
            {
                float height = Original[index];
                float size = MapsFile.WorldMapTileDim;
                var point = new Vector2(JobA.Col(index, Dimension), JobA.Row(index, Dimension)) *
                    (size / (Dimension - 1));
                float border = Mathf.Min(Mathf.Min(point.x, point.y), Mathf.Min(size - point.x, size - point.y));
                if (height <= Beach || border <= 0f || Location.Contains(point))
                {
                    Heights[index] = height;
                    return;
                }

                float weight = 0f, influence = 0f, weightedTarget = 0f;
                foreach (var curve in Curves)
                {
                    float t = curve.Progress(point);
                    var center = curve.At(t);
                    float offset = Vector2.Distance(point, center);
                    float bank = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(curve.Radius + 0.8f, curve.Radius + 9f, offset));
                    if (bank <= 0f)
                        continue;
                    float reach = 14f / Mathf.Max(1f, curve.Span.magnitude);
                    float target = (SampleHeight(Original, Dimension, center) * 2f +
                        SampleHeight(Original, Dimension, curve.At(Mathf.Clamp01(t - reach))) +
                        SampleHeight(Original, Dimension, curve.At(Mathf.Clamp01(t + reach)))) * 0.25f;
                    float contribution = bank * bank * bank;
                    weight += contribution;
                    weightedTarget += target * contribution;
                    influence = Mathf.Max(influence, bank);
                }
                if (weight <= 0f)
                {
                    Heights[index] = height;
                    return;
                }
                float delta = weightedTarget / weight - height;
                float seam = Mathf.SmoothStep(0f, 1f, border / 17f);
                float coast = Mathf.SmoothStep(0f, 1f, (height - Beach) * 70f);
                Heights[index] = Mathf.Max(Beach, height + Mathf.Clamp(delta, -MaxEarthwork, MaxEarthwork) *
                    influence * seam * coast);
            }

        }

        static float SampleHeight(NativeArray<float> heights, int dimension, Vector2 point)
        {
            var sample = point * ((dimension - 1f) / MapsFile.WorldMapTileDim);
            float x = Mathf.Clamp(sample.x, 0f, dimension - 1f);
            float y = Mathf.Clamp(sample.y, 0f, dimension - 1f);
            int left = Mathf.Min(dimension - 2, Mathf.FloorToInt(x));
            int bottom = Mathf.Min(dimension - 2, Mathf.FloorToInt(y));
            float a = Mathf.Lerp(heights[JobA.Idx(bottom, left, dimension)], heights[JobA.Idx(bottom, left + 1, dimension)], x - left);
            float b = Mathf.Lerp(heights[JobA.Idx(bottom + 1, left, dimension)], heights[JobA.Idx(bottom + 1, left + 1, dimension)], x - left);
            return Mathf.Lerp(a, b, y - bottom);
        }
    }
}
