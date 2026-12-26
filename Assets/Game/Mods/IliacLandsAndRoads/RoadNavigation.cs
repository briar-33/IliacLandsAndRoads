using System.Collections;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using UnityEngine;

namespace IliacLandsAndRoads
{
    internal static partial class RegionalRoads
    {
        internal const int Side = MapsFile.WorldMapTileDim;
        static readonly Dictionary<Vector2Int, RoadSurface> surfaces = new Dictionary<Vector2Int, RoadSurface>();

        // Resolve junctions using the same links as the painter, expanding new regions
        // only as needed. Exhausting the frontier gives the nearest reachable road.
        internal static IEnumerator Plan(Vector2Int start, Vector2Int goal, List<Vector2Int> route)
        {
            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            var parent = new Dictionary<Vector2Int, Vector2Int>();
            var costs = new Dictionary<Vector2Int, int>();
            var frontier = new SortedSet<(int score, int x, int y, int cost)>();
            var loaded = new HashSet<int>();
            var nearest = start;
            parent[start] = start;
            costs[start] = 0;
            frontier.Add((0, start.x, start.y, 0));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (frontier.Count != 0)
            {
                if (timer.ElapsedMilliseconds >= 5)
                {
                    yield return null;
                    timer.Restart();
                }
                var head = frontier.Min;
                frontier.Remove(head);
                var p = new Vector2Int(head.x, head.y);
                if (costs[p] != head.cost) continue;
                if ((p - goal).sqrMagnitude < (nearest - goal).sqrMagnitude)
                    nearest = p;
                if (p == goal) break;
                int region = maps.GetPoliticIndex(p.x, p.y) - 128;
                if (region >= 0 && region < maps.RegionCount && loaded.Add(region))
                    GetRegion(region);
                List<Vector3> exits;
                if (!connections.TryGetValue(p, out exits)) continue;
                foreach (var link in exits)
                {
                    var q = p + new Vector2Int((int)link.x, -(int)link.y);
                    int cost = head.cost + (link.x == 0 || link.y == 0 ? 10 : 14);
                    if (costs.TryGetValue(q, out int prior) && prior <= cost) continue;
                    costs[q] = cost;
                    parent[q] = p;
                    int dx = Mathf.Abs(q.x - goal.x), dy = Mathf.Abs(q.y - goal.y);
                    frontier.Add((cost + 10 * Mathf.Max(dx, dy) + 4 * Mathf.Min(dx, dy), q.x, q.y, cost));
                }
            }
            for (var p = nearest; ; p = parent[p])
            {
                route.Add(p);
                if (p == start) break;
            }
            route.Reverse();
        }

        internal static bool OnRoad(Vector2Int pixel, Vector2 local)
        {
            return surfaces.TryGetValue(pixel, out var surface) && surface.Has(local);
        }

        internal static bool Segment(Vector2Int pixel, Vector2 from, Vector2 target, bool final, List<Vector2> path)
        {
            path.Clear();
            if (!surfaces.TryGetValue(pixel, out var surface)) return false;
            return surface.Trace(from, target, final, path);
        }

        // A terrain tile is 6.4 Unity units across. Keep the actual painted footprint
        // rather than inferring a straight line or following unrelated natural dirt.
        sealed class RoadSurface
        {
            readonly bool draw = RoadMaterials.Enabled;
            public byte[] Coverage;
            public void Stamp(int x, int y, float inset, bool paved)
            {
                if (!draw || inset < -1.15f) return;
                if (Coverage == null) Coverage = new byte[2 * (Side+1) * (Side+1)];
                int i = 2 * (x + y * (Side+1));
                byte value = (byte)(255f * Mathf.Clamp01(.5f + inset * .44f));
                if (value > Coverage[i]) Coverage[i] = value;
                if (paved && value > Coverage[i+1]) Coverage[i+1] = value;
            }

            // Reconstruct boundary samples from shared exits. Street routing and
            // gate approaches can change the tangent inside a chunk.
            public void MatchBorders(List<Vector3> exits, List<Vector3> corners)
            {
                if (Coverage == null) return;
                for (int i = 0; i <= Side; i++)
                {
                    Clear(i, 0); Clear(i, Side); Clear(0, i); Clear(Side, i);
                }
                foreach (var exit in exits)
                {
                    int x = (int)((1 + exit.x) * Side / 2);
                    int y = (int)((1 + exit.y) * Side / 2);
                    for (int j = -5; j <= 5; j++)
                    {
                        float distance = Mathf.Abs(j) * (exit.x * exit.y != 0 ? .70710678f : 1f);
                        if (exit.y != 0 && x+j >= 0 && x+j <= Side)
                            Stamp(x+j,y,LaneRadius(exit.z)-distance,Pave(exit.z));
                        if (exit.x != 0 && y+j >= 0 && y+j <= Side)
                            Stamp(x,y+j,LaneRadius(exit.z)-distance,Pave(exit.z));
                    }
                }
                foreach (var corner in corners)
                    StampCorner(new Vector2((1+corner.x)*Side/2,(1+corner.y)*Side/2), corner,
                        LaneRadius(corner.z), Pave(corner.z));
            }

            void Clear(int x, int y)
            {
                int i = 2 * (x + y * (Side+1));
                Coverage[i] = Coverage[i+1] = 0;
            }

            public void StampCell(int index, bool paved)
            {
                int x = index % Side, y = index / Side;
                for (int j = 0; j <= 1; j++)
                for (int i = 0; i <= 1; i++)
                    Stamp(x+i, y+j, .18f, paved);
            }

            public void StampCorner(Vector2 tip, Vector3 corner, float radius, bool paved)
            {
                for (int y = 0; y <= 5; y++)
                for (int x = 0; x <= 5; x++)
                    Stamp((int)tip.x - x*(int)corner.x, (int)tip.y - y*(int)corner.y,
                        radius - (x+y)*.70710678f, paved);
            }

            readonly BitArray mask = new BitArray(Side * Side);
            BitArray exterior;
            public bool Contains(int i) { return mask[i]; }

            public void SetBypass(Rect bounds)
            {
                exterior = new BitArray(mask);
                for (int i = 0; i < mask.Length; i++)
                    if (mask[i] && bounds.Contains(Center(i))) exterior[i] = false;
            }

            public void Mark(int i) { mask[i] = true; }

            static int Index(Vector2 p)
            {
                int x = Mathf.Clamp(Mathf.FloorToInt(p.x), 0, Side - 1);
                int y = Mathf.Clamp(Mathf.FloorToInt(p.y), 0, Side - 1);
                return x + y * Side;
            }

            static Vector2 Center(int i) { return new Vector2(i % Side + .5f, i / Side + .5f); }
            public bool Has(Vector2 p) { return mask[Index(p)]; }

            static bool Clear(Vector2 a, Vector2 b, BitArray lanes)
            {
                int steps = Mathf.CeilToInt(Vector2.Distance(a, b) * 5);
                for (int i = 1; i < steps; i++)
                    if (!lanes[Index(Vector2.Lerp(a, b, (float)i / steps))]) return false;
                return true;
            }

            internal bool Trace(Vector2 from, Vector2 target, bool final, List<Vector2> path)
            {
                if (!final && exterior != null && exterior[Index(from)])
                {
                    if (Search(from, target, false, path, exterior)) return true;
                    path.Clear();
                }
                return Search(from, target, final, path, mask);
            }

            static bool Search(Vector2 from, Vector2 target, bool final, List<Vector2> path, BitArray lanes)
            {
                int start = Index(from);
                if (!lanes[start]) return false;
                int best = start;
                float distance = (Center(start) - target).sqrMagnitude;
                var parent = new int[lanes.Length];
                var cost = new int[lanes.Length];
                var queue = new SortedSet<(int cost, int index)>();
                queue.Add((1, start));
                cost[start] = 1;
                while (queue.Count > 0)
                {
                    var entry = queue.Min;
                    queue.Remove(entry);
                    int i = entry.index;
                    if (cost[i] != entry.cost) continue;
                    float d = (Center(i) - target).sqrMagnitude;
                    if (d < distance) { best = i; distance = d; }
                    if (distance <= .5f) break;
                    foreach (var step in directions)
                    {
                        int x = i % Side + step.x, y = i / Side + step.y;
                        if (x < 0 || y < 0 || x >= Side || y >= Side) continue;
                        int next = x + y * Side;
                        if (!lanes[next]) continue;
                        int weight = step.x == 0 || step.y == 0 ? 10 : 14;
                        if ((x > 0 && !lanes[next - 1]) || (x + 1 < Side && !lanes[next + 1]) ||
                            (y > 0 && !lanes[next - Side]) || (y + 1 < Side && !lanes[next + Side]))
                            weight += 6;
                        int candidate = cost[i] + weight;
                        if (cost[next] != 0 && cost[next] <= candidate) continue;
                        parent[next] = i;
                        cost[next] = candidate;
                        queue.Add((candidate, next));
                    }
                }
                for (int i = best; i != start; i = parent[i]) path.Add(Center(i));
                path.Reverse();
                // Short line-of-sight passes suppress grid zigzags without cutting bends.
                int count = 0;
                for (int i = 0; i < path.Count;)
                {
                    int j = Mathf.Min(i + 5, path.Count - 1);
                    while (j > i && !Clear(from, path[j], lanes)) --j;
                    from = path[j];
                    path[count++] = from;
                    i = j + 1;
                }
                path.RemoveRange(count, path.Count - count);
                if (!final && distance <= 1.3f)
                {
                    path.Add(target);
                    return true;
                }
                return final;
            }
        }
    }
}
