using System.Collections.Generic;
using DaggerfallConnect;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace IliacLandsAndRoads
{
    internal static partial class RegionalRoads
    {
        static bool NeedsLoop(DFLocation location)
        {
            var type = location.MapTableData.LocationType;
            return type == DFRegion.LocationTypes.TownCity || IsRoadSettlement(location) ||
                type == DFRegion.LocationTypes.Tavern;
        }

        // Doors are spawned later. Reserve the complete exterior blocks, even when
        // their ground tiles are transparent or the location uses a custom offset.
        static Rect ProtectedSite(DFLocation location)
        {
            var origin = TerrainHelper.GetLocationTerrainTileOrigin(location);
            var data = location.Exterior.ExteriorData;
            const int block = RMBLayout.RMBTilesPerBlock;
            return new Rect(origin.X - 2, origin.Y - 2, data.Width * block + 4, data.Height * block + 4);
        }

        // Group the existing approaches by actual tile connectivity. Interior
        // fragments that do not reach any map-pixel exit are not destinations.
        static int[] ApproachGroups(RoadSurface surface, List<Vector3> links)
        {
            if (links.Count < 2) return null;
            var groups = new int[Side * Side];
            var queue = new Queue<int>();
            int group = 0;
            foreach (var link in links)
            {
                int x = Mathf.Clamp((int)((1 + link.x) * Side / 2), 0, Side - 1);
                int y = Mathf.Clamp((int)((1 + link.y) * Side / 2), 0, Side - 1);
                int start = x + y * Side;
                if (!surface.Contains(start) || groups[start] != 0) continue;
                groups[start] = ++group;
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    foreach (var step in directions)
                    {
                        int u = i % Side + step.x, v = i / Side + step.y;
                        if (u < 0 || u >= Side || v < 0 || v >= Side) continue;
                        int next = u + v * Side;
                        if (groups[next] != 0 || !surface.Contains(next)) continue;
                        groups[next] = group;
                        queue.Enqueue(next);
                    }
                }
            }
            return group > 1 ? groups : null;
        }

        // Only local tile data is changed. The region map and inter-region graph
        // continue to see a single junction per settlement.
        internal static void AddBypass(ref MapPixelData pixel, DFLocation location, ITerrainSampler sampler,
            JobHandle ready, byte[] lookup, ref NativeArray<byte> edges)
        {
            if (!pixel.hasLocation) return;
            var type = location.MapTableData.LocationType;
            bool city = type == DFRegion.LocationTypes.TownCity;
            bool loop = NeedsLoop(location);
            var key = new Vector2Int(pixel.mapPixelX, pixel.mapPixelY);
            if (!connections.ContainsKey(key) || !surfaces.TryGetValue(key, out var surface)) return;

            // DFU added clearance to the inclusive tile bounds. Recover the actual
            // footprint, including offset homes and unused space in 8x8 locations.
            var bounds = pixel.locationRect;
            int padding = city ? 3 : 2;
            bounds = Rect.MinMaxRect(bounds.xMin + padding, bounds.yMin + padding,
                bounds.xMax - padding + 1, bounds.yMax - padding + 1);
            if (!VillageThroughRoads && IsRoadSettlement(location))
                bounds = ProtectedSite(location);
            int[] groups = null;
            if (!loop)
            {
                groups = ApproachGroups(surface, connections[key]);
                if (groups == null) return;
                bounds = ProtectedSite(location);
            }
            if (bounds.width <= 0 || bounds.height <= 0 || bounds.xMin < 3 || bounds.yMin < 3 ||
                bounds.xMax > Side - 3 || bounds.yMax > Side - 3) return;

            // Sample the active terrain provider after its height jobs, including
            // any grading already applied to the incoming roads.
            ready.Complete();
            var heights = pixel.heightmapData;
            int dim = sampler.HeightmapDimension;
            float beach = sampler.OceanElevation / sampler.MaxTerrainHeight;
            var tiles = pixel.tilemapData;
            float Elevation(int i)
            {
                if (tiles[i] != 0 && !surface.Contains(i)) return -1;
                Vector2 pos = new Vector2(i % Side + .5f, i / Side + .5f);
                float height = SampleHeight(heights, dim, pos * ((dim - 1f) / Side));
                return height <= beach ? -1 : (height - beach) * sampler.MaxTerrainHeight;
            }

            var segments = FindBypass(bounds, city ? 6 : 4, Elevation, groups);
            if (segments.Count == 0) return;

            // Sweep a continuous dirt strip, combining corner coverage at joins.
            float radius = city ? 1.48f : 1.15f;
            var coverage = new Dictionary<int, int>();
            bool connected = false;
            foreach (var segment in segments)
            {
                int i = segment.from, next = segment.to;
                int x = i % Side, y = i / Side;
                Vector2 a = new Vector2(x + .5f, y + .5f);
                Vector2 span = new Vector2(next % Side - x, next / Side - y);
                for (int v = Mathf.Max(1, y - 2); v <= Mathf.Min(Side - 2, y + 2); v++)
                for (int u = Mathf.Max(1, x - 2); u <= Mathf.Min(Side - 2, x + 2); u++)
                {
                    int slot = u + v * Side;
                    if (bounds.Contains(new Vector2(u + .5f, v + .5f))) continue;
                    int bits = 0;
                    for (int c = 0; c < 4; c++)
                    {
                        Vector2 d = new Vector2(u + (c & 1), v + (c >> 1)) - a;
                        float t = Mathf.Clamp01(Vector2.Dot(d, span) / span.sqrMagnitude);
                        if ((d - span * t).sqrMagnitude <= radius * radius) bits |= 1 << c;
                    }
                    if (bits == 0 || Elevation(slot) < 0) continue;
                    if (surface.Contains(slot)) connected = true;
                    coverage.TryGetValue(slot, out int old);
                    coverage[slot] = bits | old;
                }
            }
            if (!connected) return;
            if (!edges.IsCreated)
            {
                edges = new NativeArray<byte>(Side * Side, Allocator.TempJob);
                pixel.nativeArrayList.Add(edges);
            }
            foreach (var pair in coverage)
            {
                int i = pair.Key;
                int bits = pair.Value | edges[i];
                if (surface.Contains(i) || bits == 15)
                {
                    if (tiles[i] != PavedTile)
                        tiles[i] = bits == 15 && Pave(2) ? PavedTile : DirtTile;
                    edges[i] = 0;
                    surface.StampCell(i, tiles[i] == PavedTile);
                    surface.Mark(i);
                }
                else if (tiles[i] == 0)
                {
                    edges[i] = (byte)bits;
                    if ((bits & (bits - 1)) != 0)
                    {
                        tiles[i] = lookup[16 + bits];
                        surface.Mark(i);
                    }
                }
            }
            if (loop) surface.SetBypass(bounds);
        }

        // Cut the annulus north of the settlement. A path between opposite
        // banks of this cut must go around the entire footprint. The last
        // one-tile step closes the loop. Never paint a failed search.
        // For a dungeon or landmark leave the annulus uncut. Search from the
        // main approach to each disconnected arm and share common path sections.
        static List<(int from, int to)> FindBypass(Rect bounds, int setback, System.Func<int, float> elevation, int[] groups)
        {
            var result = new List<(int from, int to)>();
            int cut = Mathf.RoundToInt(bounds.center.x);
            var height = new float[Side * Side];
            var weight = new int[height.Length];
            int start = -1, error = int.MaxValue;
            for (int y = Mathf.Max(1, (int)bounds.yMin - 10); y < Mathf.Min(Side - 1, (int)bounds.yMax + 10); y++)
            for (int x = Mathf.Max(1, (int)bounds.xMin - 10); x < Mathf.Min(Side - 1, (int)bounds.xMax + 10); x++)
            {
                float dx = Mathf.Max(0, Mathf.Max(bounds.xMin - x - .5f, x + .5f - bounds.xMax));
                float dy = Mathf.Max(0, Mathf.Max(bounds.yMin - y - .5f, y + .5f - bounds.yMax));
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                if (d < (groups == null ? 1.5f : .5f) || d > 10) continue;
                int i = x + y * Side;
                height[i] = elevation(i);
                if (height[i] <= 0) continue;
                weight[i] = Mathf.RoundToInt((d - setback) * (d - setback) * 2);
                if (x == cut && y >= bounds.yMax && height[i - 1] > 0 &&
                    Mathf.Abs(height[i] - height[i - 1]) <= 2 && weight[i] < error)
                {
                    error = weight[i];
                    start = i;
                }
            }
            if (groups == null && start < 0) return result;
            var costs = new int[height.Length];
            var parent = new int[height.Length];
            var frontier = new SortedSet<(int cost, int index)>();
            var joined = new HashSet<int>();
            if (groups == null)
            {
                costs[start] = 1;
                frontier.Add((1, start));
            }
            else
            {
                for (int i = 0; i < groups.Length; ++i)
                {
                    if (groups[i] != 1 || height[i] <= 0) continue;
                    costs[i] = 1;
                    frontier.Add((1, i));
                }
            }
            while (frontier.Count != 0)
            {
                var node = frontier.Min;
                frontier.Remove(node);
                int i = node.index;
                if (costs[i] != node.cost) continue;
                if (groups == null && i == start - 1)
                {
                    result.Add((start, i));
                    for (; i != start; i = parent[i]) result.Add((i, parent[i]));
                    return result;
                }
                if (groups != null && groups[i] > 1 && joined.Add(groups[i]))
                {
                    for (int j = i; costs[j] > 1; j = parent[j])
                        result.Add((j, parent[j]));
                }
                int x = i % Side, y = i / Side;
                foreach (var step in directions)
                {
                    if (groups == null && y >= bounds.center.y && (x < cut) != (x + step.x < cut)) continue;
                    int n = i + step.x + step.y * Side;
                    if (height[n] <= 0) continue;
                    bool diagonal = step.x != 0 && step.y != 0;
                    if (diagonal && (height[i + step.x] <= 0 || height[i + step.y * Side] <= 0)) continue;
                    float rise = Mathf.Abs(height[n] - height[i]);
                    if (rise > (diagonal ? 2.8f : 2f)) continue;
                    int cost = node.cost + (diagonal ? 14 : 10) + weight[n] + Mathf.RoundToInt(rise * rise * 18);
                    if (costs[n] != 0 && costs[n] <= cost) continue;
                    parent[n] = i;
                    costs[n] = cost;
                    frontier.Add((cost, n));
                }
            }
            return result;
        }
    }
}
