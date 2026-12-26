using System;
using System.IO;
using System.Collections.Generic;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallWorkshop.Utility.AssetInjection;
using RMBLayout = DaggerfallWorkshop.Utility.RMBLayout;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace IliacLandsAndRoads
{
    internal sealed class LandsTerrain : DefaultTerrainSampler
    {
        public override int Version { get { return 810435; } }

        float relief = 3f;
        Func<float, float, float> horizonHeight;
        readonly Dictionary<Vector2Int, float> cornerHeights = new Dictionary<Vector2Int, float>();
        readonly Dictionary<Vector2Int, Vector3> cityPlatforms = new Dictionary<Vector2Int, Vector3>();
        readonly List<Vector3> nearbyCities = new List<Vector3>();
        internal static LandsTerrain Rivers;
        internal static Shader WaterShader;
        int threshold = 32;
        float widthScale = 1;
        const int Side = MapsFile.WorldMapTileDim;
        readonly List<Vector4> reaches = new List<Vector4>();

        // Probe the same bicubic base and relief as the terrain sampler.
        // Leave out fine noise so small bumps do not steer the river.
        // Cache the 3x3 interior of each WOODS record once for the whole
        // network. The stock sampler reverses its Y axis before interpolation.
        byte[,] reliefGrid;
        bool[,] nearCity;
        readonly HashSet<Vector2Int> protectedCorners=new HashSet<Vector2Int>();
        long locationStamp;
        void ReadLocations()
        {
            // Probing saddles revisits tiles out of order. Avoid searching
            // dozens of empty location records on every such visit.
            nearCity=new bool[MapsFile.MaxMapPixelX+1,MapsFile.MaxMapPixelY+1];
            var reader=DaggerfallUnity.Instance.ContentReader;
            int range=Mathf.CeilToInt(cityRadius+.71f);
            for (int y=0;y<=MapsFile.MaxMapPixelY;y++)
            for (int x=0;x<=MapsFile.MaxMapPixelX;x++)
            {
                if (!reader.HasLocation(x,y,out var site)) continue;
                locationStamp=unchecked(locationStamp*1000003+((y*W+x)*256+(int)site.LocationType));
                for(int j=y-1;j<=y;j++)
                for(int i=x;i<=x+1;i++) protectedCorners.Add(new Vector2Int(i,j));
                if(site.LocationType!=DFRegion.LocationTypes.TownCity) continue;
                for (int j=Math.Max(0,y-range);j<=Math.Min(MapsFile.MaxMapPixelY,y+range);j++)
                for (int i=Math.Max(0,x-range);i<=Math.Min(MapsFile.MaxMapPixelX,x+range);i++)
                    nearCity[i,j]=true;
            }
        }

        void ReadRelief()
        {
            var woods=DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
            reliefGrid=new byte[MapsFile.MaxMapPixelX*3+6,MapsFile.MaxMapPixelY*3+6];
            for (int y=0;y<=MapsFile.MaxMapPixelY+1;y++)
            for (int x=0;x<=MapsFile.MaxMapPixelX+1;x++)
            {
                var cell=woods.GetLargeMapData(x-1,y-1);
                for (int j=0;j<3;j++)
                for (int i=0;i<3;i++)
                    reliefGrid[x*3+i,y*3+j]=cell[i+1,j+1];
            }
        }

        Vector2Int sampleTile=new Vector2Int(-1,-1);
        Vector4 mountainCorners,foldCorners;
        float FoldMask(int x,int y)
        {
            if(Rivers==this) return protectedCorners.Contains(new Vector2Int(x,y)) ? 0 : 1;
            // With rivers disabled no global location index is built.
            var reader=DaggerfallUnity.Instance.ContentReader;
            for(int j=Math.Max(0,y);j<=Math.Min(y+1,MapsFile.MaxMapPixelY);j++)
            for(int i=Math.Max(0,x-1);i<=Math.Min(x,MapsFile.MaxMapPixelX);i++)
                if(reader.HasLocation(i,j,out _)) return 0;
            return 1;
        }
        Vector4 FoldCorners(int x,int y) => new Vector4(FoldMask(x,y),FoldMask(x+1,y),
            FoldMask(x,y-1),FoldMask(x+1,y-1));
        static float Interpolate(Vector4 a,float u,float v) =>
            Mathf.Lerp(Mathf.Lerp(a.x,a.y,u),Mathf.Lerp(a.z,a.w,u),v);
        // x = regional elevation, y = influence. The same lattice drives the
        // route probes, loaded terrain and distant horizon.
        Vector2[] basin;
        static float Blend(float original,Vector2 a,Vector2 b,Vector2 c,Vector2 d,float u,float v)
        {
            Vector2 value=Vector2.Lerp(Vector2.Lerp(a,b,u),Vector2.Lerp(c,d,u),v);
            return Mathf.Lerp(original,value.x,value.y);
        }

        float BasinHeight(Vector2 p,float original)
        {
            if(basin==null) return original;
            float x=Mathf.Clamp(p.x*Grid,0,W-1), y=Mathf.Clamp(p.y*Grid,0,H-1);
            int i=Math.Min((int)x,W-2),j=Math.Min((int)y,H-2),n=i+j*W;
            return Blend(original,basin[n],basin[n+1],basin[n+W],basin[n+W+1],x-i,y-j);
        }

        float ValleyHeight(Vector2 p)
        {
            if(basin==null) return OriginalHeight(p);
            float x=p.x*Grid,y=p.y*Grid;
            int i=Math.Min((int)x,W-2),j=Math.Min((int)y,H-2),n=i+j*W;
            if(basin[n].y==1 && basin[n+1].y==1 && basin[n+W].y==1 && basin[n+W+1].y==1)
            {
                float u=x-i,v=y-j;
                float a=basin[n].x+(basin[n+1].x-basin[n].x)*u;
                float b=basin[n+W].x+(basin[n+W+1].x-basin[n+W].x)*u;
                return a+(b-a)*v;
            }
            return BasinHeight(p,OriginalHeight(p));
        }
        float OriginalHeight(Vector2 p)
        {
            var woods = DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
            int x = Mathf.FloorToInt(p.x), y = Mathf.CeilToInt(p.y);
            float u = p.x-x, v = y-p.y;
            float Row(int j) => TerrainHelper.CubicInterpolator(
                woods.GetHeightMapValue(x-2,j), woods.GetHeightMapValue(x-1,j),
                woods.GetHeightMapValue(x,j), woods.GetHeightMapValue(x+1,j), u);
            float stock = TerrainHelper.CubicInterpolator(Row(y+1),Row(y),Row(y-1),Row(y-2),v)*8f;
            // Terrain publishes a rescaled WOODS field. Never dispatch its GPU
            // sampler for lookahead: that also reserves the live tile cache.
            if(external!=null && mountainHeight==null)
                return Mathf.Clamp(stock*(MeanTerrainHeightScale/8f),OceanElevation,MaxTerrainHeight);
            int ix=(int)(3*u),iy=(int)(3*v);
            int left=3*x+ix,top=3*y+5-iy;
            float NoiseRow(int j) => TerrainHelper.CubicInterpolator(reliefGrid[left,j],reliefGrid[left+1,j],
                reliefGrid[left+2,j],reliefGrid[left+3,j],3*u-ix);
            stock+=4*TerrainHelper.CubicInterpolator(NoiseRow(top),NoiseRow(top-1),
                NoiseRow(top-2),NoiseRow(top-3),3*v-iy);
            if(mountainHeight!=null)
            {
                int side=HeightmapDimension-1;
                return MountainSample(stock+FineNoise(x*side+Mathf.RoundToInt(u*side),
                    (MapsFile.MaxMapPixelY-y)*side+Mathf.RoundToInt(v*side)),x,y,u,v);
            }
            stock+=.55f;
            if (sampleTile.x!=x || sampleTile.y!=y)
            {
                sampleTile=new Vector2Int(x,y);
                if (nearCity[x,y]) FindNearbyCities(x+.5f,y-.5f,.71f);
                else nearbyCities.Clear();
                foldCorners=FoldCorners(x,y);
                mountainCorners=new Vector4(MountainWeight(x,y),MountainWeight(x+1,y),
                    MountainWeight(x,y-1),MountainWeight(x+1,y-1));
            }
            float mountains = Mathf.Lerp(Mathf.Lerp(mountainCorners.x,mountainCorners.y,u),
                Mathf.Lerp(mountainCorners.z,mountainCorners.w,u),v);
            float height=Mathf.Min(MaxTerrainHeight,Shape(p.x,p.y,Mathf.Clamp(stock,OceanElevation,MaxTerrainHeight),
                OceanElevation,BeachElevation,mountains,relief,MaxTerrainHeight,Interpolate(foldCorners,u,v)));
            if (nearbyCities.Count==0) return height;
            var grade=new CityGrade();
            foreach (var city in nearbyCities) grade.Include(city,p.x,p.y);
            return grade.Apply(height,BeachElevation);
        }


        // Keep one reach per upstream corner. Requests for individual tiles
        // read the same network as the map and Horizon, regardless of load order.
        const int Steps=20;
        Vector4[][] channels;
        // D-infinity on eight triangular facets. The descent vector is
        // projected onto the facet if its direction lies outside the wedge.
        static void Rain(int n,float[] heights,bool[] sites,float[] rain,int[] ring)
        {
            float best=0,share=0;
            int first=-1,second=-1;
            for(int i=0;i<8;i++)
            {
                int a=n+ring[i], b=n+ring[(i+1)%8];
                if((i&1)!=0) { int tmp=a;a=b;b=tmp; }
                if(sites[a]) continue;
                float u=heights[n]-heights[a], v=heights[a]-heights[b];
                float slope,weight;
                if(v<=0 || sites[b] || sites[n+(b-a)])
                {
                    slope=u;weight=0;
                }
                else if(v>=u)
                {
                    slope=(u+v)*.70710678f;weight=1;
                }
                else
                {
                    slope=Mathf.Sqrt(u*u+v*v);
                    weight=Mathf.Atan2(v,u)*(4/Mathf.PI);
                }
                if(slope<=best) continue;
                best=slope;first=a;second=b;share=weight;
            }
            if(first<0) return; // Real sink: no artificial outlet.
            rain[first]+=rain[n]*(1-share);
            rain[second]+=rain[n]*share;
        }

        // Validate each reach before fitting continuous bends. Any small rise
        // must fit inside the available bed cut, never above natural ground.
        bool Trace(int n,int k,float[] ground,float tail,Vector4[] path)
        {
            Vector2 a=Corner(n), b=Corner(k);
            Vector2 normal=new Vector2(a.y-b.y,b.x-a.x).normalized;
            float phase=(n%97)*.37f;
            float start=Mathf.Max(OceanElevation,ground[n]-.22f);
            for(int attempt=0;attempt<6;attempt++)
            {
                float offset=attempt<2 ? 0 : (attempt%2==0 ? 1 : -1)*(attempt/2)*.045f;
                float level=start;
                path[0]=new Vector4(a.x,a.y,0,start);
                bool valid=true;
                for(int j=1;j<Steps;j++)
                {
                    float t=j/(float)Steps,q=1-t;
                    float bend=attempt==0 ? 0 : offset+.008f*Mathf.Sin(4*t+phase);
                    Vector2 p=Vector2.Lerp(a,b,t)+normal*(16*t*t*q*q*bend);
                    if(p.x<0 || p.y<0 || p.x>MapsFile.MaxMapPixelX || p.y>MapsFile.MaxMapPixelY)
                    { valid=false;break; }
                    float h=ValleyHeight(p);
                    level=Mathf.Min(level,Mathf.Max(OceanElevation,h-.12f));
                    if(level<tail || h-level>.65f) { valid=false;break; }
                    path[j]=new Vector4(p.x,p.y,0,level);
                }
                if(!valid) continue;
                path[Steps]=new Vector4(b.x,b.y,0,tail);
                for(int j=0;j<Steps;j++)
                {
                    Vector4 mid=(path[j]+path[j+1])*.5f;
                    float gap=ValleyHeight(mid)-mid.w;
                    if((gap<-.6f && mid.w>OceanElevation+.2f) || gap>.8f) { valid=false;break; }
                }
                if(valid) return true;
            }
            return false;
        }

        void Route(float[] ground,bool[] ocean,bool[] sites,int[] order,float[] seaDistance)
        {
            byte[] rockRisk=null;
            if(RegionalRoads.OutcropStamp!=0)
            {
                rockRisk=new byte[Count];
                foreach(var group in RegionalRoads.Outcrops.Values)
                foreach(var p in group)
                {
                    if(p.w<=0) continue;
                    int r=Mathf.CeilToInt(p.z*Grid)+3;
                    int cx=(int)(p.x*Grid),cy=(int)(p.y*Grid);
                    for(int y=Math.Max(0,cy-r);y<=Math.Min(H-1,cy+r);y++)
                    for(int x=Math.Max(0,cx-r);x<=Math.Min(W-1,cx+r);x++)
                    {
                        int n=x+y*W;
                        float weight=1-Vector2.Distance(Corner(n),p)/(p.z+.065f);
                        if(weight>0) rockRisk[n]=(byte)Mathf.Max(rockRisk[n],weight*255);
                    }
                }
            }
            var ring=new[]{1,W+1,W,W-1,-1,-W-1,-W,1-W};
            int count=0;
            var rain=new float[Count];
            var next=new int[Count];
            var path=new Vector4[Steps+1];
            var seaBound=new bool[Count];
            for(int n=0;n<Count;n++)
            {
                next[n]=-2;
                if(ocean[n]) { next[n]=-1;seaBound[n]=true;continue; }
                if(sites[n] || (rockRisk!=null && rockRisk[n]>60)) continue;
                int x=n%W,y=n/W;
                if(x==0 || x==W-1 || y==0 || y==H-1)
                {
                    int inward=x==0 ? 1 : x==W-1 ? -1 : y==0 ? W : -W;
                    if(ground[n+inward]>ground[n]) next[n]=-1;
                    continue;
                }
                rain[n]=1;
                order[count++]=n;
            }
            var keys=new float[count];
            for(int i=0;i<count;i++) keys[i]=ground[order[i]];
            Array.Sort(keys,order,0,count);
            for(int i=count-1;i>=0;i--) Rain(order[i],ground,sites,rain,ring);

            // Validate downstream connectivity once per cell. Prefer ocean
            // basins, then the steepest drop into a well supplied channel.
            var reachLength=new float[Count];
            var choices=new int[8];
            var scores=new float[8];
            for(int i=0;i<count;i++)
            {
                int n=order[i],num=0;
                for(int j=0;j<8;j++)
                {
                    int k=n+ring[j];
                    if(next[k]==-2 || ground[k]>=ground[n]) continue;
                    bool diagonal=(j&1)!=0;
                    if(diagonal)
                    {
                        int a=n+ring[j-1],b=n+ring[(j+1)%8];
                        if(sites[a] || sites[b] || next[a]==b || next[b]==a) continue;
                    }
                    float drop=(ground[n]-ground[k])*(diagonal ? .7071f : 1);
                    // Check progressively wider cross sections. Allow more
                    // relief beyond the valley floor, especially on spurs.
                    float bankPenalty=0;
                    int side=ring[(j+2)%8];
                    bool divide=false;
                    for(int r=1;r<=5;r++)
                    {
                        if(n%W<r || n%W>=W-r || n/W<r || n/W>=H-r) break;
                        float left=ground[n]-ground[n-r*side],right=ground[n]-ground[n+r*side];
                        float tolerance=r<=3 ? .5f : 2*(r-3);
                        if(Mathf.Min(left,right)>tolerance) { divide=true; break; }
                        if(r==2) bankPenalty=Mathf.Max(0,Mathf.Max(left,right))/(1+drop);
                    }
                    if(divide) continue;
                    float turn=next[k]<0 ? 0 : 1-Vector2.Dot((Corner(k)-Corner(n)).normalized,
                        (Corner(next[k])-Corner(k)).normalized);
                    float score=(seaBound[k]?10000:0)+(seaDistance[n]<14 ? 8*(seaDistance[n]-seaDistance[k]) : 0)+Mathf.Sqrt(drop)*.10f+
                        Mathf.Sqrt(rain[k])*.08f+reachLength[k]*2.75f-turn*1.85f-bankPenalty*1.1f;
                    if(rockRisk!=null) score-=rockRisk[k]*.65f;
                    int pos=num++;
                    while(pos>0 && scores[pos-1]<score)
                    {
                        scores[pos]=scores[pos-1];choices[pos]=choices[pos-1];pos--;
                    }
                    scores[pos]=score;choices[pos]=k;
                }
                for(int j=0;j<num;j++)
                {
                    int k=choices[j];
                    if(!Trace(n,k,ground,Mathf.Max(OceanElevation,ground[k]-.22f),path)) continue;
                    reachLength[n]=reachLength[k]+Vector2.Distance(Corner(n),Corner(k));
                    next[n]=k;seaBound[n]=seaBound[k];break;
                }
            }

            // Keep the longest complete stem per outlet. Compare different
            // basins by inland extent as well as length to avoid coastal loops.
            const float km=.8192f;
            var stems=new Dictionary<int,int>();
            var upstream=new int[Count];
            for(int i=count-1;i>=0;i--)
            {
                int n=order[i],k=next[n];
                if(k<0) continue;
                int head=upstream[n]==0 ? n : upstream[n];
                if(upstream[k]==0 || reachLength[head]+seaDistance[head]*.65f>reachLength[upstream[k]]+seaDistance[upstream[k]]*.65f) upstream[k]=head;
                if(next[k]<0 && reachLength[upstream[k]]*km>=6) stems[k]=upstream[k];
            }
            var maps=DaggerfallUnity.Instance.ContentReader.MapFileReader;
            var ranked=new List<KeyValuePair<float,int>>();
            foreach(var pair in stems)
            {
                int mouth=pair.Key,source=pair.Value;
                float length=reachLength[source]*km;
                float extent=Vector2.Distance(Corner(source),Corner(mouth))*km;
                if(extent<Mathf.Min(9,length*.4f) || extent<length*.30f) continue;
                var regions=new Dictionary<int,float>();
                for(int m=source;m!=mouth;m=next[m])
                {
                    int region=maps.GetPoliticIndex(Math.Min(999,m%W/Grid),Math.Min(499,(m/W+Grid-1)/Grid));
                    if(region<128) continue;
                    regions.TryGetValue(region,out float covered);
                    regions[region]=covered+km*(reachLength[m]-reachLength[next[m]]);
                }
                int crossed=0;
                foreach(float covered in regions.Values) if(covered>=3) crossed++;
                float score=length+extent+seaDistance[source]*.85f+Mathf.Min(45,(ground[source]-OceanElevation)*.10f)+MountainWeight(source%W/Grid,source/W/Grid)*40
                    +Mathf.Min(10,Mathf.Sqrt(rain[mouth]))+Math.Max(0,crossed-1)*32;
                ranked.Add(new KeyValuePair<float,int>(score+(seaBound[source]?1000:0),source));
            }
            ranked.Sort((a,b)=>b.Key.CompareTo(a.Key));
            var routes=new Vector4[Count][];
            var mouths=new List<Vector2>();
            void Draw(int start,int stop,float width)
            {
                float total=reachLength[start]-reachLength[stop];
                for(int n=start;n!=stop;n=next[n])
                {
                    int k=next[n];
                    var reach=new Vector4[Steps+1];
                    if(!Trace(n,k,ground,Mathf.Max(OceanElevation,ground[k]-.22f),reach))
                        throw new InvalidOperationException("Inconsistent downstream profile");
                    for(int j=0;j<=Steps;j++)
                    {
                        float remaining=Mathf.Lerp(reachLength[n],reachLength[k],j/(float)Steps)-reachLength[stop];
                        // Leave more than half a diagonal cell after the
                        // shader clips its 0.4-cell margin at the shoreline.
                        const float spring=1.12f;
                        // Keep spring widths, then fan out along the lower
                        // reach. FitBanks still limits both banks on slopes.
                        float progress=Mathf.Clamp01(1-remaining/total);
                        float growth=progress*Mathf.SmoothStep(.6f,1f,progress);
                        reach[j].z=Mathf.Clamp(Mathf.Lerp(spring,width,growth)*widthScale,spring,12)/Side;
                    }
                    routes[n]=reach;
                }
            }
            // Keep the longest rivers first. Sparse regions can qualify
            // in later passes, without restoring every short coastal stream.
            int budget=Mathf.Clamp(2048/threshold,8,96);
            foreach(float minimum in new[]{22f,16f,12f,8f,6f})
            {
                if(mouths.Count>=budget || (minimum<12 && mouths.Count>=5)) break;
                foreach(var pair in ranked)
                {
                    int source=pair.Value,end=source;
                    if(reachLength[source]*km<minimum || routes[source]!=null) continue;
                    if(!seaBound[source] && mouths.Count>=2) break;
                    while(next[end]>=0) end=next[end];
                    Vector2 pos=Corner(end);
                    float spacing=MountainWeight(source%W/Grid,source/W/Grid)>.25f ? 7 : 12;
                    if(mouths.Exists(other=>Vector2.Distance(other,pos)*km<spacing)) continue;
                    mouths.Add(pos);
                    Draw(source,end,Mathf.Clamp(7+reachLength[source]*.056f,8,12));
                    var start=Corner(source);
                    int region=maps.GetPoliticIndex(Math.Min(999,source%W/Grid),Math.Min(499,(source/W+Grid-1)/Grid))-128;
                    string name=region>=0 && region<maps.RegionCount ? maps.GetRegionName(region) : "Wilderness";
                    Debug.Log($"[Lands: Rivers] {name} ({start.x:F0}, {start.y:F0}) -> ({pos.x:F0}, {pos.y:F0}), {reachLength[source]*km:F1} km");
                    if(mouths.Count>=budget || (minimum<12 && mouths.Count>=5)) break;
                }
            }
            Debug.Log($"[Lands: Rivers] Main rivers: {mouths.Count}");
            // Attach only substantial tributaries to selected main stems.
            var branches=new List<KeyValuePair<float,int>>();
            for(int i=0;i<count;i++)
            {
                int n=order[i],k=next[n];
                if(k<0 || routes[n]!=null || routes[k]==null || upstream[n]==0) continue;
                float length=(reachLength[upstream[n]]-reachLength[k])*km;
                if(length>=4) branches.Add(new KeyValuePair<float,int>(length,upstream[n]));
            }
            branches.Sort((a,b)=>b.Key.CompareTo(a.Key));
            var joins=new List<Vector2>();
            foreach(var pair in branches)
            {
                int source=pair.Value,end=source;
                while(routes[end]==null) end=next[end];
                Vector2 pos=Corner(end);
                if(joins.Exists(other=>Vector2.Distance(pos,other)*km<6)) continue;
                joins.Add(pos);
                Draw(source,end,Mathf.Clamp(routes[end][0].z*Side/widthScale*.85f,3.3f,7));
            }
            RoundBends(routes,next);
            ShapeStreams(routes,next,sites);
            FitBanks(routes,next);
            channels=routes;
            if(basin!=null) LimitBasins();
            clearance=null;
            bendX=bendY=null;
            reliefGrid=null;
            nearCity=null;
        }

        // Reduce width on cross-slopes before rasterising the banks. Use
        // the same horizontal water level on both sides. Propagate narrow
        // spots along the stream so an isolated rock cannot notch the edge.
        void FitBanks(Vector4[][] routes,int[] next)
        {
            for(int n=0;n<Count;n++)
            {
                var line=routes[n];
                if(line==null) continue;
                for(int j=0;j<=Steps;j++)
                {
                    Vector2 tangent=(Vector2)(line[Math.Min(Steps,j+1)]-line[Math.Max(0,j-1)]);
                    Vector2 side=new Vector2(-tangent.y,tangent.x).normalized/Side;
                    Vector2 center=line[j];
                    float level=line[j].w;
                    for(float r=1.5f;r<=line[j].z*Side+.5f;r+=.5f)
                    {
                        Vector2 a=center+side*r,b=center-side*r;
                        if(a.x<0 || b.x<0 || a.y<0 || b.y<0 ||
                           a.x>MapsFile.MaxMapPixelX || b.x>MapsFile.MaxMapPixelX ||
                           a.y>MapsFile.MaxMapPixelY || b.y>MapsFile.MaxMapPixelY) break;
                        float left=ValleyHeight(a)-level,right=ValleyHeight(b)-level;
                        if(Mathf.Max(left,right)<.74f && Mathf.Min(left,right)>-.48f) continue;
                        line[j].z=Mathf.Min(line[j].z,Mathf.Max(1.16f,r-.5f)/Side);
                        break;
                    }
                }
            }
            // One smoothing pass in each direction per reach. Keep the
            // wider main river independent at tributary junctions.
            var incoming=new byte[Count];
            for(int n=0;n<Count;n++) if(routes[n]!=null) incoming[next[n]]++;
            for(int pass=0;pass<4;pass++)
            for(int n=0;n<Count;n++)
            {
                var line=routes[n];
                if(line==null) continue;
                var after=routes[next[n]];
                if(after!=null && incoming[next[n]]==1)
                    after[0].z=line[Steps].z=Mathf.Min(after[0].z,line[Steps].z);
                for(int j=Steps-1;j>=0;j--)
                    line[j].z=Mathf.Min(line[j].z,line[j+1].z+.12f*Vector2.Distance(line[j],line[j+1]));
                for(int j=1;j<=Steps;j++)
                    line[j].z=Mathf.Min(line[j].z,line[j-1].z+.12f*Vector2.Distance(line[j],line[j-1]));
            }
        }

        // Trim both reaches at a junction and fit a tangent quadratic.
        // Only accept a curve if every sampled water level still descends
        // and the unmodified ground fits the shallow bed. Pin confluences.
        void RoundBends(Vector4[][] routes,int[] next)
        {
            var incoming=new byte[Count];
            for(int n=0;n<Count;n++) if(routes[n]!=null) incoming[next[n]]++;
            var curve=new Vector4[Steps+1];
            for(int n=0;n<Count;n++)
            {
                var a=routes[n];
                if(a==null) continue;
                int k=next[n];
                var b=routes[k];
                if(b==null || incoming[k]!=1) continue;
                for(int span=Steps/2;span>=2;span--)
                {
                    Vector4 left=a[Steps-span],right=b[span],control=b[0];
                    float level=left.w;
                    bool valid=true;
                    for(int i=1;i<2*span;i++)
                    {
                        float t=i/(2f*span),q=1-t;
                        Vector4 p=left*(q*q)+control*(2*t*q)+right*(t*t);
                        float h=ValleyHeight(p);
                        level=Mathf.Min(level,Mathf.Max(OceanElevation,h-.16f));
                        if(level<right.w || h-level>.57f) { valid=false;break; }
                        p.w=level;
                        curve[i]=p;
                    }
                    if(!valid) continue;
                    curve[0]=left;curve[2*span]=right;
                    for(int i=1;i<=2*span;i++)
                    {
                        Vector4 mid=(curve[i-1]+curve[i])*.5f;
                        float gap=ValleyHeight(mid)-mid.w;
                        if((gap<-.6f && mid.w>OceanElevation+.2f) || gap>.8f) { valid=false;break; }
                    }
                    if(!valid) continue;
                    for(int i=1;i<=span;i++) a[Steps-span+i]=curve[i];
                    for(int i=0;i<span;i++) b[i]=curve[span+i];
                    break;
                }
            }
        }

        // Treat each uninterrupted stream as one curve. The height profile,
        // junctions and outlets stay fixed. Only move within the existing valley.
        void ShapeStreams(Vector4[][] routes,int[] next,bool[] sites)
        {
            var incoming=new byte[Count];
            for(int n=0;n<Count;n++) if(routes[n]!=null) incoming[next[n]]++;
            var reaches=new List<Vector4[]>();
            for(int start=0;start<Count;start++)
            {
                if(routes[start]==null || incoming[start]==1) continue;
                reaches.Clear();
                int k=start;
                do
                {
                    reaches.Add(routes[k]);
                    k=next[k];
                } while(routes[k]!=null && incoming[k]==1);

                int end=reaches.Count*Steps;
                var line=new Vector4[end+1];
                for(int r=0;r<reaches.Count;r++)
                    Array.Copy(reaches[r],0,line,r*Steps,Steps+1);
                var original=(Vector4[])line.Clone();
                var amplitude=new float[end+1];
                var shift=new Vector2[end+1];
                float distance=0,phase=(start%997)*.137f;
                for(int i=1;i<end;i++)
                {
                    distance+=Vector2.Distance(original[i-1],original[i]);
                    int radius=Math.Min(32,Math.Min(i,end-i));
                    Vector2 tangent=((Vector2)(original[i+radius]-original[i-radius])).normalized;
                    Vector2 normal=new Vector2(-tangent.y,tangent.x);
                    // A triangular kernel removes the routing grid's corners.
                    Vector2 smooth=Vector2.zero;
                    for(int j=1;j<=radius;j++)
                        smooth+=(Vector2)(original[i-j]+original[i+j]-2*original[i])*(radius+1-j);
                    smooth/=((radius+1)*(radius+1));
                    float wave=.085f*Mathf.Sin(4.7f*distance+phase+1.1f*Mathf.Sin(1.9f*distance))
                              +.024f*Mathf.Sin(10.3f*distance-phase);
                    Vector2 delta=Vector2.ClampMagnitude(smooth+normal*(wave*Mathf.SmoothStep(0,1,radius/32f)),.115f);
                    shift[i]=delta;
                    for(float scale=1;scale>=.03125f;scale*=.5f)
                    {
                        if(!Fits(original[i]+(Vector4)(scale*delta))) continue;
                        amplitude[i]=scale;
                        break;
                    }
                }
                // Spread every restriction over both approaches. A smooth
                // envelope avoids pinching a wide bend down to one point.
                amplitude[0]=amplitude[end]=1;
                for(int pass=0;pass<6;pass++)
                {
                    bool ok=true;
                    for(int i=1;i<end;i++)
                    {
                        float scale=amplitude[i];
                        for(int j=Math.Max(0,i-24);j<=Math.Min(end,i+24);j++)
                        {
                            float t=Mathf.Abs(j-i)/24f;
                            scale=Mathf.Min(scale,amplitude[j]+t*t*(3-2*t));
                        }
                        line[i]=original[i]+(Vector4)(shift[i]*scale);
                        if(scale>0 && !Fits(line[i]))
                        {
                            amplitude[i]=0;
                            ok=false;
                        }
                    }
                    if(ok) break;
                    if(pass==5) Array.Copy(original,line,end+1);
                }
                // Relax the remaining tight corners on progressively
                // shorter spans, keeping the longitudinal profile pinned.
                for(int span=4;span>=1;span/=2)
                for(int pass=0;pass<2;pass++)
                for(int j=span;j<=end-span;j++)
                {
                    int i=pass==0 ? j : end-j;
                    Vector2 move=(Vector2)(line[i-span]+line[i+span]-2*line[i])*.28f;
                    if(move.sqrMagnitude<.00000004f) continue;
                    move=Vector2.ClampMagnitude(move,.002f*span);
                    Vector4 p=line[i]+(Vector4)move;
                    if(Vector2.Distance(p,original[i])<=.115f && Fits(p)) line[i]=p;
                }
                // Where relief constrains the fit, attenuate the whole bend
                // instead of letting an isolated vertex turn back on itself.
                for(int pass=0;pass<8;pass++)
                {
                    bool ok=true;
                    for(int i=1;i<end;i++)
                    {
                        Vector2 a=line[i]-line[i-1],b=line[i+1]-line[i];
                        float dot=Vector2.Dot(a,b);
                        if(dot>0 && dot*dot>.96f*a.sqrMagnitude*b.sqrMagnitude) continue;
                        if(Vector2.Dot(a.normalized,b.normalized)>=
                            Vector2.Dot(((Vector2)(original[i]-original[i-1])).normalized,
                                        ((Vector2)(original[i+1]-original[i])).normalized)-.0001f) continue;
                        ok=false;
                        int extent=10+pass*4;
                        for(int j=Math.Max(1,i-extent);j<=Math.Min(i+extent,end-1);j++)
                        {
                            float t=Mathf.SmoothStep(0,1,(Mathf.Abs(j-i)-2f)/(extent-2));
                            Vector4 p=original[j]+(line[j]-original[j])*t;
                            line[j]=Fits(p) ? p : original[j];
                        }
                    }
                    if(ok) break;
                }
                // Recheck both sides of any reverted point. The original
                // route has already passed these midpoint tests.
                for(int i=1;i<=end;i++)
                {
                    Vector4 mid=(line[i-1]+line[i])*.5f;
                    float gap=ValleyHeight(mid)-mid.w;
                    if(gap<=.8f && (gap>=-.6f || mid.w<=OceanElevation+.2f)) continue;
                    if(line[i-1].Equals(original[i-1]) && line[i].Equals(original[i])) continue;
                    line[i-1]=original[i-1];
                    line[i]=original[i];
                    i=Math.Max(0,i-2);
                }
                for(int r=0;r<reaches.Count;r++)
                    Array.Copy(line,r*Steps,reaches[r],0,Steps+1);
            }

            bool Fits(Vector4 p)
            {
                if(p.x<0 || p.y<0 || p.x>MapsFile.MaxMapPixelX || p.y>MapsFile.MaxMapPixelY) return false;
                int x=(int)p.x*Grid,y=Mathf.CeilToInt(p.y)*Grid;
                if(x<W-1 && y>0 && sites[x+1+(y-1)*W]) return false;
                float gap=ValleyHeight(p)-p.w;
                return gap>=-.10f && gap<=.64f;
            }
        }

        // Map pixels cover many world samples. Skip subpixel segments and
        // visit just the rectangular page, including displaced grid cells.
        internal void ExportMap(Vector2 origin,int width,int height,int zoom,List<Vector4> output)
        {
            if(channels==null) BuildDrainage();
            int stride=zoom==1 ? 5 : 2;
            int right=Math.Min(W-1,Mathf.CeilToInt(origin.x+width+3)*Grid);
            int top=Math.Min(H-1,Mathf.CeilToInt(origin.y+height+3)*Grid);
            for(int y=Math.Max(0,Mathf.FloorToInt(origin.y-4)*Grid);y<=top;y++)
            for(int x=Math.Max(0,Mathf.FloorToInt(origin.x-3)*Grid);x<=right;x++)
            {
                var path=channels[x+y*W];
                if(path==null) continue;
                for(int i=0;i<Steps;i+=stride)
                {
                    output.Add(path[i]);
                    output.Add(path[i+stride]);
                }
            }
        }

        internal void ExportRivers(int cx,int cy,int radius,List<Vector4> output)
        {
            if (channels==null) BuildDrainage();
            for (int y=Math.Max(0,(cy-radius-4)*Grid);y<=Math.Min(H-1,(cy+radius+3)*Grid);y++)
            for (int x=Math.Max(0,(cx-radius-3)*Grid);x<=Math.Min(W-1,(cx+radius+4)*Grid);x++)
            {
                int id=x+y*W;
                var route=channels[id];
                if (route==null) continue;
                for (int i=0;i<Steps;i++)
                {
                    Vector4 a=route[i],b=route[i+1];
                    float margin=Mathf.Max(Mathf.Abs(a.z),Mathf.Abs(b.z))+.025f;
                    if (Mathf.Max(a.x,b.x)<cx-radius-margin || Mathf.Min(a.x,b.x)>cx+radius+1+margin ||
                        Mathf.Max(a.y,b.y)<cy-radius-1-margin || Mathf.Min(a.y,b.y)>cy+radius+margin) continue;
                    output.Add(a);
                    output.Add(b);
                }
            }
        }


        internal sealed class Channel
        {
            internal const int Count = (Side+1)*(Side+1);
            internal readonly byte[] Wet = new byte[Count];
            internal readonly float[] Distance = new float[Count];
            internal readonly Vector2[] Flow = new Vector2[Count];
            internal readonly float[] Level = new float[Count];
            internal const float Depth = 1.5f;
            // Wet includes a dry margin for linear interpolation in RoadRiver.
            // Only lower the ground inside the channel radius.
            internal static float Cut(float wet) => Mathf.SmoothStep(0,1,(wet-.262f)/.21f);
        }

        internal Channel Survey(int x, int y, Rect site)
        {
            reaches.Clear();
            ExportRivers(x,y,0,reaches);
            const int dim = Side+1;
            Channel channel = null;
            Vector2 origin = new Vector2(x,y);
            for (int k=0;k<reaches.Count;k+=2)
            {
                Vector2 a = ((Vector2)reaches[k]-origin)*Side;
                Vector2 b = ((Vector2)reaches[k+1]-origin)*Side;
                a.y = -a.y;
                b.y = -b.y;
                // Project in world grid coordinates so adjacent tiles use
                // identical arithmetic for shared vertices near the map edge.
                Vector2 start=(Vector2)reaches[k]*Side;
                Vector2 d=(Vector2)reaches[k+1]*Side-start;
                float inv = 1f/Mathf.Max(.00001f,d.sqrMagnitude);
                Vector2 downstream=d.normalized;
                float radius = Mathf.Abs(reaches[k].z)*Side;
                float endRadius = Mathf.Abs(reaches[k+1].z)*Side;
                Vector2 pad = Vector2.one*(Mathf.Max(radius,endRadius)+1.65f);
                Vector2 lo = Vector2.Max(Vector2.zero, Vector2.Min(a,b)-pad);
                Vector2 hi = Vector2.Min(Vector2.one*Side, Vector2.Max(a,b)+pad);
                if (hi.x<lo.x || hi.y<lo.y) continue;
                if (channel==null) channel = new Channel();
                for (int v=(int)lo.y; v<=hi.y; v++)
                for (int u=(int)lo.x; u<=hi.x; u++)
                {
                    Vector2 point = new Vector2(u,v);
                    Vector2 rel = new Vector2(x*Side+u,y*Side-v)-start;
                    float t = Mathf.Clamp01(Vector2.Dot(rel,d)*inv);
                    float dist = (rel-d*t).magnitude;
                    float r = Mathf.Lerp(radius,endRadius,t);
                    float edge = dist-r;
                    if (edge>=1.65f) continue;
                    int index = u+dim*v;
                    // RoadRiver clips at .36. Keep a linear distance field on
                    // both sides so triangle interpolation preserves the contour.
                    float wet = Mathf.Clamp01(.262f-edge*.245f);
                    if (site.width>0)
                    {
                        float gap = Vector2.Distance(point,new Vector2(Mathf.Clamp(u,site.xMin,site.xMax),Mathf.Clamp(v,site.yMin,site.yMax)));
                        wet *= Mathf.SmoothStep(0,1,gap/8);
                    }
                    byte coverage = (byte)Mathf.RoundToInt(255*wet);
                    // Keep the level and footprint on the same reach at a
                    // confluence. Resolve equal masks by nearest projection.
                    if (coverage<channel.Wet[index]) continue;
                    if (coverage==channel.Wet[index] && channel.Distance[index]>0 &&
                        channel.Distance[index]<=dist) continue;
                    channel.Wet[index]=coverage;
                    channel.Flow[index]=downstream;
                    channel.Distance[index]=Mathf.Max(.00001f,dist);
                    channel.Level[index]=Mathf.Lerp(reaches[k].w,reaches[k+1].w,t);
                }
            }
            return channel;
        }

        internal struct Incise : IJobParallelFor
        {
            public NativeArray<float> Heights;
            [ReadOnly] public NativeArray<byte> Wet;
            public int Dimension;
            [ReadOnly] public NativeArray<float> Level;
            public float Depth, Sea, Scale;
            public void Execute(int index)
            {
                float step = Side/(float)(Dimension-1);
                float x = JobA.Col(index,Dimension)*step, y = JobA.Row(index,Dimension)*step;
                int u = Mathf.Min(Side-1,(int)x), v = Mathf.Min(Side-1,(int)y);
                int a = u+v*(Side+1), b = a+Side+1;
                float wet = Mathf.Lerp(Mathf.Lerp(Wet[a],Wet[a+1],x-u),
                    Mathf.Lerp(Wet[b],Wet[b+1],x-u),y-v)/255f;
                float cut=Channel.Cut(wet);
                if (cut<=0 || Heights[index]<=Sea) return;
                float water=Mathf.Lerp(Mathf.Lerp(Level[a],Level[a+1],x-u),
                    Mathf.Lerp(Level[b],Level[b+1],x-u),y-v)*Scale;
                float ground=Heights[index];
                // Limit the excavation, never fill terrain below the water.
                if (water-ground>Depth) return;
                cut=Mathf.Min(cut,Mathf.Max(0,1.18f+(ground-water)/Depth));
                Heights[index]=Mathf.Max(Sea,ground-Depth*cut);
            }
        }

        readonly Dictionary<Vector2Int, float> mountainWeights = new Dictionary<Vector2Int, float>();

        [Invoke(StateManager.StateTypes.Start, 0)]
        public static void Install(InitParams args)
        {
            var dfu = DaggerfallUnity.Instance;
            var settings = args.Mod.HasSettings ? args.Mod.GetSettings() : null;
            RegionalRoads.VillageThroughRoads = settings == null || settings.GetValue<bool>("Roads", "VillageThroughRoads");
            RegionalRoads.SurfaceMode = settings == null ? 1 :
                Mathf.Clamp(settings.GetValue<int>("Roads", "RoadSurface"), 0, 2);
            // Other mods assign providers in Awake and Start. Bind once after both.
            StreamingWorld.OnPreInitWorld += Bind;
            args.Mod.IsReady = true;
            void Bind()
            {
                StreamingWorld.OnPreInitWorld -= Bind;
                RegionalRoads.ReadOutcrops();
                RegionalRoads.IndexPeaks();
                var active=dfu.TerrainSampler;
                var texture=dfu.TerrainTexturing;
                var material=dfu.TerrainMaterialProvider;
                var nature=dfu.TerrainNature;
                var planner=new LandsTerrain();
                bool mountains=planner.BindMountains(active);
                bool useExternal=active.GetType().FullName=="Monobelisk.InterestingTerrainSampler" || mountains;
                if(useExternal || RegionalRoads.Outcrops.Count>0) BindFoundations();
                bool wilderness=texture.GetType().FullName=="WildernessOverhaul.WOTerrainTexturing";
                string provider=material.GetType().FullName;
                bool biomes=provider=="WorldOfDaggerfall.WODTilemapTextureArrayTerrainMaterialProvider" ||
                    provider=="WorldOfDaggerfall.WODTilemapTerrainMaterialProvider";
                if(settings!=null)
                    planner.relief=Mathf.Clamp(settings.GetValue<int>("Terrain","MountainousnessPercent"),0,600)/100f;
                if(active.GetType()==typeof(DefaultTerrainSampler)) dfu.TerrainSampler=planner;
                else if(useExternal)
                {
                    planner.external=active;
                    planner.relief=0; // The external sampler owns mountain amplitudes.
                    planner.MaxTerrainHeight=active.MaxTerrainHeight;
                    planner.HeightmapDimension=active.HeightmapDimension;
                    planner.OceanElevation=active.OceanElevation;
                    planner.BeachElevation=active.BeachElevation;
                    planner.MeanTerrainHeightScale=active.MeanTerrainHeightScale;
                }
                else Debug.LogWarning("[Lands] Unsupported terrain sampler "+active.GetType()+" ? rivers disabled.");
                if(wilderness || texture.GetType()==typeof(DefaultTerrainTexturing))
                {
                    bool array=material.GetType()==typeof(TilemapTextureArrayTerrainMaterialProvider) ||
                        provider=="WorldOfDaggerfall.WODTilemapTextureArrayTerrainMaterialProvider";
                    if((array || biomes || material.GetType()==typeof(TilemapTerrainMaterialProvider)) &&
                        SystemInfo.SupportsTextureFormat(TextureFormat.RG16))
                    {
                        var shader=args.Mod.GetAsset<Shader>(array ? "RoadArray.shader" : "RoadAtlas.shader");
                        if(shader && shader.isSupported)
                            dfu.TerrainMaterialProvider=new RoadMaterials(material,shader,biomes);
                    }
                    if(RoadMaterials.Enabled && (useExternal || dfu.TerrainSampler==planner) &&
                        (settings==null || settings.GetValue<bool>("Rivers","RiversEnabled")))
                    {
                        WaterShader=args.Mod.GetAsset<Shader>("RoadRiver.shader");
                        if(WaterShader && WaterShader.isSupported)
                        {
                            Rivers=planner;
                            if(settings!=null)
                            {
                                Rivers.threshold=3200/Mathf.Clamp(settings.GetValue<int>("Rivers","RiverDensityPercent"),25,300);
                                Rivers.widthScale=Mathf.Clamp(settings.GetValue<int>("Rivers","RiverWidthPercent"),50,250)/100f;
                            }
                        }
                    }
                    dfu.TerrainTexturing=new SettlementRoads(wilderness ? texture : null,useExternal ? Rivers : null);
                    var travel=new GameObject("Iliac Bay Enhancements - Road Travel");
                    UnityEngine.Object.DontDestroyOnLoad(travel);
                    travel.AddComponent<RoadTravel>();
                    ConnectRoads();
                }
                if(useExternal || dfu.TerrainSampler==planner)
                {
                    planner.horizonHeight=planner.SampleHorizon;
                    planner.ConnectHorizon();
                }
                bool dense=settings!=null && settings.GetValue<bool>("Vegetation","DenseForests");
                int percent=dense ? settings.GetValue<int>("Vegetation","ForestDensityPercent") : 100;
                if(nature?.GetType().FullName=="WOTerrainNature")
                    dfu.TerrainNature=new WildernessNature(nature,percent);
                else if(dense && nature?.GetType()==typeof(DefaultTerrainNature))
                    dfu.TerrainNature=new DenseForestNature(percent);
                Debug.Log($"[Lands] Terrain={active.GetType().Name}, texturing={texture.GetType().Name}, material={provider}, nature={nature?.GetType().Name}, roads={RoadMaterials.Enabled}, rivers={Rivers!=null}");
            }
        }

        static System.Reflection.FieldInfo locationField,kindField,prefabField;
        static int adjustedSites;
        static void BindFoundations()
        {
            StreamingWorld.OnCreateLocationGameObject+=GroundSettlement;
            foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var data=assembly.GetType("LocationLoader.LocationData",false);
                if(data==null || !typeof(Component).IsAssignableFrom(data)) continue;
                locationField=data.GetField("Location");
                kindField=locationField?.FieldType.GetField("type");
                prefabField=locationField?.FieldType.GetField("prefab");
                if(kindField!=null && prefabField!=null)
                {
                    var pending=new HashSet<DaggerfallTerrain>();
                    DaggerfallTerrain.OnPromoteTerrainData+=(chunk,terrainData)=>pending.Add(chunk);
                    StreamingWorld.OnUpdateTerrainsEnd+=()=>
                    {
                        foreach(var tile in pending)
                        {
                            if(!tile || !tile.isActiveAndEnabled) continue;
                            var surface=tile.GetComponent<Terrain>();
                            if(surface && surface.terrainData) GroundAddedSites(tile,surface.terrainData);
                        }
                        pending.Clear();
                    };
                }
                break;
            }
        }

        static void GroundSettlement(DaggerfallLocation site)
        {
            var summary=site.Summary;
            var world=GameManager.Instance.StreamingWorld;
            var chunk=world.GetTerrainFromPixel(summary.MapPixelX,summary.MapPixelY);
            var terrain=chunk ? chunk.GetComponent<Terrain>() : null;
            if(!terrain || !terrain.terrainData) return;
            var location=summary.LegacyLocation;
            var origin=TerrainHelper.GetLocationTerrainTileOrigin(location);
            var area=location.Exterior.ExteriorData;
            if(area.Width==0 || area.Height==0) return;
            float half=RMBLayout.RMBSide*.5f;
            float x=origin.X*RMBLayout.RMBTileSide+area.Width*half;
            float z=origin.Y*RMBLayout.RMBTileSide+area.Height*half;
            GroundSite(site.transform,terrain.transform,terrain.terrainData,x,z,half*.45f);
        }

        // Registered after Location Loader. Type 0 is a ground site. Rocks,
        // floating objects and coastline placements use different rules.
        static void GroundAddedSites(DaggerfallTerrain chunk,TerrainData terrain)
        {
            foreach(Transform child in chunk.transform)
            {
                var data=child.GetComponent(locationField.DeclaringType);
                if(!data) continue;
                var instance=locationField.GetValue(data);
                if(instance==null || !(kindField.GetValue(instance) is int kind) || kind!=0 ||
                    !(prefabField.GetValue(instance) is string name) ||
                    !name.StartsWith("WOD_",StringComparison.OrdinalIgnoreCase)) continue;
                var p=child.localPosition;
                GroundSite(child,chunk.transform,terrain,p.x,p.z,6.4f);
            }
        }

        static void GroundSite(Transform site,Transform chunk,TerrainData terrain,float x,float z,float radius)
        {
            var size=terrain.size;
            if(x<0 || z<0 || x>size.x || z>size.z) return;
            var pos=site.position;
            float Height(float dx,float dz) => chunk.position.y+terrain.GetInterpolatedHeight(
                Mathf.Clamp01((x+dx)/size.x),Mathf.Clamp01((z+dz)/size.z));
            float center=Height(0,0);
            if(!(pos.y>center+.6f)) return;
            // Keep the entire root together and avoid sinking buildings on a slope.
            float support=center;
            for(int j=-1;j<=1;j++)
            for(int i=-1;i<=1;i++)
                support=Mathf.Max(support,Height(i*radius,j*radius));
            if(!(pos.y>support+.6f)) return;
            if(++adjustedSites<=20)
                Debug.Log($"[Lands] Grounded {site.name} by {pos.y-support:F2} m on {chunk.name}");
            pos.y=support;
            site.position=pos;
        }

        // Mountains And Hills 1.02 applies its terrain function after the
        // normal DFU height calculation. Bind once, without loading a second sampler.
        delegate float MountainHeight(float height,int row,int column,int mapX,int mapY,float side);
        MountainHeight mountainHeight;
        bool BindMountains(ITerrainSampler sampler)
        {
            var type=sampler.GetType();
            if(type.FullName!="MountainsAndHillsTerrainSampler") return false;
            var method=type.GetMethod("AddHeightMap",System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,null,
                new[]{typeof(float),typeof(int),typeof(int),typeof(int),typeof(int),typeof(float)},null);
            if(method==null || method.ReturnType!=typeof(float)) return false;
            mountainHeight=(MountainHeight)Delegate.CreateDelegate(typeof(MountainHeight),method,false);
            return mountainHeight!=null;
        }

        static float FineNoise(int x,int y)
        {
            return TerrainHelper.GetNoise(x,y,.3f,.5f,.5f,1)*TerrainHelper.GetNoise(x,y,.9f,.5f,.5f,1)*10f;
        }

        float MountainSample(float stock,int x,int y,float u,float v)
        {
            int side=HeightmapDimension-1;
            float normalized=Mathf.Clamp(stock,OceanElevation,MaxTerrainHeight)/MaxTerrainHeight;
            // Heightmaps are stored transposed. The provider takes northing first.
            return mountainHeight(normalized,Mathf.RoundToInt(v*side),Mathf.RoundToInt(u*side),
                x,y,side)*MaxTerrainHeight;
        }

        ITerrainSampler external;
        internal JobHandle PrepareValleys(ref MapPixelData pixel,JobHandle dependency)
        {
            if(channels==null) BuildDrainage();
            return ApplyBasin(ref pixel,dependency);
        }

        static void ConnectRoads()
        {
            var horizon = ModManager.Instance.GetModFromGUID("fba5e94c-e2b9-432d-a17d-dcddfdac125e");
            if(horizon?.MessageReceiver!=null && RegionalRoads.Outcrops.Count>0)
                ModManager.Instance.SendModMessage(horizon.Title,"SetOutcrops",RegionalRoads.Outcrops);
            if(horizon?.MessageReceiver!=null && RoadMaterials.Archive!=null)
                ModManager.Instance.SendModMessage(horizon.Title,"SetGroundArchive",RoadMaterials.Archive);
            if (horizon?.MessageReceiver != null && DaggerfallUnity.Instance.TerrainTexturing is SettlementRoads)
                ModManager.Instance.SendModMessage(horizon.Title, "SetRoadSource",
                    new Action<int, int, int, List<Vector4>>(RegionalRoads.ExportRoads));
            if (Rivers != null && horizon?.MessageReceiver != null && RoadMaterials.Enabled)
            {
                ModManager.Instance.SendModMessage(horizon.Title, "SetRiverSource",
                    new Action<int, int, int, List<Vector4>>(Rivers.ExportRivers));
            }
        }

        // WO reads the low six bits of the tile index for placement. Give it
        // a temporary eligibility map without altering the rendered terrain.
        sealed class WildernessNature : ITerrainNature
        {
            readonly ITerrainNature source;
            readonly int density;
            public int ForestPercent => density;
            public bool NatureMeshUsed => source.NatureMeshUsed;
            public WildernessNature(ITerrainNature source,int percent)
            {
                this.source=source;
                density=Mathf.Clamp(percent,25,400);
            }
            public void LayoutNature(DaggerfallTerrain chunk,DaggerfallBillboardBatch batch,float scale,int distance)
            {
                var roads=chunk.GetComponent<RoadTexture>();
                var original=chunk.MapData.tilemapSamples;
                var forest=density==100 ? null : new BiomePatch(chunk.MapPixelX,chunk.MapPixelY,false);
                if((roads && roads.HasMask) || (forest!=null && forest.HasForest))
                {
                    var tiles=(byte[,])original.Clone();
                    var random=new System.Random(TerrainHelper.MakeTerrainKey(chunk.MapPixelX,chunk.MapPixelY));
                    const int size=MapsFile.WorldMapTileDim;
                    for(int y=0;y<size;y++)
                    for(int x=0;x<size;x++)
                    {
                        if(roads && (roads.BlocksTree(x,y) || roads.BlocksTree(x+1,y) ||
                            roads.BlocksTree(x,y+1) || roads.BlocksTree(x+1,y+1)))
                        {
                            tiles[x,y]=0;
                            continue;
                        }
                        int tile=tiles[x,y]&63;
                        if(forest==null || !forest.HasForest || (tile!=1 && tile!=2)) continue;
                        float weight=forest.Forest(x/(float)size,y/(float)size).x;
                        if(density<100 && random.NextDouble()<weight*(100-density)/100f) tiles[x,y]=0;
                        if(density>100 && tile==1 && random.NextDouble()<weight*(density-100)/300f) tiles[x,y]=2;
                    }
                    chunk.MapData.tilemapSamples=tiles;
                }
                try { source.LayoutNature(chunk,batch,scale,distance); }
                finally { chunk.MapData.tilemapSamples=original; }
            }
        }

        sealed class DenseForestNature : DefaultTerrainNature
        {
            readonly float density;

            public DenseForestNature(int percent)
            {
                density = Mathf.Clamp(percent, 25, 400) / 100f;
            }

            public override void LayoutNature(DaggerfallTerrain chunk, DaggerfallBillboardBatch batch,
                float terrainScale, int terrainDist)
            {
                var patch = new BiomePatch(chunk.MapPixelX, chunk.MapPixelY, false);
                if (!patch.HasForest)
                {
                    base.LayoutNature(chunk, batch, terrainScale, terrainDist);
                    return;
                }

                var terrain = chunk.GetComponent<Terrain>();
                if (!terrain || !terrain.terrainData)
                    return;
                var data = terrain.terrainData;
                var sampler = DaggerfallUnity.Instance.TerrainSampler;
                var rect = chunk.MapData.locationRect;
                bool hasLocation = chunk.MapData.hasLocation;
                if (hasLocation)
                    rect = Rect.MinMaxRect(rect.xMin - natureClearance, rect.yMin - natureClearance,
                        rect.xMax + natureClearance, rect.yMax + natureClearance);
                var random = new System.Random(TerrainHelper.MakeTerrainKey(chunk.MapPixelX, chunk.MapPixelY));
                const int size = MapsFile.WorldMapTileDim;
                float step = data.size.x / size;
                var roads=chunk.GetComponent<RoadTexture>();
                int billboardCount=0;
                batch.Clear();
                MeshReplacement.ClearNatureGameObjects(terrain);
                // At high density, favour tall trees within DFU's batch limit.
                float canopy=Mathf.SmoothStep(0,1,(density-2f)*.5f);
                var trees=new List<int>(31);
                if(canopy>0 && DaggerfallUnity.Instance.MaterialReader.GetCachedMaterialAtlas(batch.TextureArchive,out var atlas))
                {
                    for(int i=1;i<Math.Min(32,atlas.recordSizes.Length);i++)
                    {
                        Vector2 sprite=atlas.recordSizes[i],scale=atlas.recordScales[i];
                        float height=sprite.y*(1+scale.y/BlocksFile.ScaleDivisor)*MeshReader.GlobalScale;
                        float width=sprite.x*(1+scale.x/BlocksFile.ScaleDivisor)*MeshReader.GlobalScale;
                        if(height>=4 && width>=1 && height<=50) trees.Add(i);
                    }
                }
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    if(roads && roads.BlocksTree(x,y)) continue;
                    if (hasLocation && rect.Contains(new Vector2(x, y)))
                        continue;
                    int tile = chunk.MapData.tilemapSamples[x, y] & 63;
                    if (tile != 1 && tile != 2 && tile != 3)
                        continue;
                    float u = x / (float)size, v = y / (float)size;
                    float steepness = data.GetSteepness(u, v);
                    if (steepness > maxSteepness)
                        continue;
                    int sampleX = Mathf.Min(sampler.HeightmapDimension - 1, (int)(u * sampler.HeightmapDimension));
                    int sampleY = Mathf.Min(sampler.HeightmapDimension - 1, (int)(v * sampler.HeightmapDimension));
                    if (chunk.MapData.heightmapSamples[sampleY, sampleX] * sampler.MaxTerrainHeight < sampler.BeachElevation)
                        continue;
                    float grove = Mathf.PerlinNoise((chunk.MapPixelX + u) * 1.7f, (chunk.MapPixelY - v) * 1.7f);
                    float chance = tile == 2 ? Mathf.Lerp(0.52f, 0.99f, grove) :
                        tile == 1 ? Mathf.Lerp(0.17f, 0.48f, grove) : 0.06f;
                    Vector4 cover = patch.Forest(u,v);
                    float natural = tile == 2 ? baseChanceOnGrass : tile == 1 ? baseChanceOnDirt : baseChanceOnStone;
                    natural *= Mathf.Clamp(chunk.MapData.worldHeight / 128f, .4f, 1f) * cover.y;
                    float probability=Mathf.Lerp(natural,Mathf.Clamp01(chance*density),cover.x);
                    if (random.NextDouble() > probability)
                        continue;
                    int record = random.Next(1, 32);
                    if(trees.Count>0 && random.NextDouble()<canopy*cover.x*Mathf.Lerp(.54f,.88f,grove))
                        record=trees[random.Next(trees.Count)];
                    if (terrainDist <= 1 && MeshReplacement.ImportNatureGameObject(batch.TextureArchive, record, terrain, x, y))
                    {
                        NatureMeshUsed = true;
                        continue;
                    }
                    if(billboardCount>=16250) continue;
                    billboardCount++;
                    var position = new Vector3(x * step, 0f, y * step);
                    position.y = terrain.SampleHeight(position + terrain.transform.position) - steepness / slopeSinkRatio;
                    batch.AddItem(record, position);
                }
                batch.Apply();
            }
        }

        void ConnectHorizon()
        {
            var horizon = ModManager.Instance.GetModFromGUID("fba5e94c-e2b9-432d-a17d-dcddfdac125e");
            if ((DaggerfallUnity.Instance.TerrainSampler == this || external!=null) && horizon?.MessageReceiver != null)
            {
                ModManager.Instance.SendModMessage(horizon.Title, "SetHeightSource", horizonHeight);
                if(Rivers==this)
                    ModManager.Instance.SendModMessage(horizon.Title,"SetBasinSource",new Func<float,float,float>(HorizonBasin));
            }
        }

        public override JobHandle ScheduleGenerateSamplesJob(ref MapPixelData pixel)
        {
            int x = pixel.mapPixelX, y = pixel.mapPixelY;
            if(Rivers==this && channels==null) BuildDrainage();
            var stock = base.ScheduleGenerateSamplesJob(ref pixel);
            var shape = new ShapeTerrain
            {
                Samples = pixel.heightmapData,
                Dimension = HeightmapDimension,
                X = pixel.mapPixelX,
                Y = pixel.mapPixelY,
                MaxHeight = MaxTerrainHeight,
                Relief = relief,
                Ocean = OceanElevation,
                Beach = BeachElevation,
                Folds = FoldCorners(x,y),
                Mountains = new Vector4(MountainWeight(x, y), MountainWeight(x + 1, y),
                    MountainWeight(x, y - 1), MountainWeight(x + 1, y - 1)),
            };
            var shaped = shape.Schedule(HeightmapDimension * HeightmapDimension, 64, stock);
            FindNearbyCities(x + 0.5f, y - 0.5f, 0.71f);
            if (nearbyCities.Count == 0)
                return ApplyBasin(ref pixel,shaped);
            var cities = new NativeArray<Vector3>(nearbyCities.Count, Allocator.TempJob);
            for (int i = 0; i < cities.Length; i++)
                cities[i] = nearbyCities[i];
            pixel.nativeArrayList.Add(cities);
            var graded = new GradeCities
            {
                Heights = pixel.heightmapData,
                Cities = cities,
                X = x,
                Y = y,
                Dimension = HeightmapDimension,
                MaxHeight = MaxTerrainHeight,
                Beach = BeachElevation,
            }.Schedule(pixel.heightmapData.Length, 64, shaped);
            return ApplyBasin(ref pixel,graded);
        }

        JobHandle ApplyBasin(ref MapPixelData pixel,JobHandle dependency)
        {
            if(basin==null) return dependency;
            int x=pixel.mapPixelX*Grid,y=pixel.mapPixelY*Grid;
            bool active=false;
            for(int j=0;j<=Grid;j++)
            for(int i=0;i<=Grid;i++)
                active |= basin[Mathf.Clamp(y-j,0,H-1)*W+Mathf.Clamp(x+i,0,W-1)].y>0;
            if(!active) return dependency;
            var patch=new NativeArray<Vector2>((Grid+1)*(Grid+1),Allocator.TempJob);
            pixel.nativeArrayList.Add(patch);
            for(int j=0;j<=Grid;j++)
            for(int i=0;i<=Grid;i++)
                patch[i+j*(Grid+1)]=basin[Mathf.Clamp(y-j,0,H-1)*W+Mathf.Clamp(x+i,0,W-1)];
            return new BasinJob { Samples=pixel.heightmapData, Patch=patch,
                Dimension=HeightmapDimension, MaxHeight=MaxTerrainHeight }
                .Schedule(pixel.heightmapData.Length,64,dependency);
        }

        struct BasinJob : IJobParallelFor
        {
            public NativeArray<float> Samples;
            [ReadOnly] public NativeArray<Vector2> Patch;
            public int Dimension;
            public float MaxHeight;
            public void Execute(int index)
            {
                float u=JobA.Col(index,Dimension)*Grid/(float)(Dimension-1);
                float v=JobA.Row(index,Dimension)*Grid/(float)(Dimension-1);
                int i=Math.Min((int)u,Grid-1),j=Math.Min((int)v,Grid-1);
                int n=i+j*(Grid+1),m=n+Grid+1;
                Samples[index]=Blend(Samples[index]*MaxHeight,Patch[n],Patch[n+1],
                    Patch[m],Patch[m+1],u-i,v-j)/MaxHeight;
            }
        }

        struct GradeCities : IJobParallelFor
        {
            public NativeArray<float> Heights;
            [ReadOnly] public NativeArray<Vector3> Cities;
            public int X, Y, Dimension;
            public float MaxHeight, Beach;

            public void Execute(int index)
            {
                float x = X + JobA.Col(index, Dimension) / (float)(Dimension - 1);
                float y = Y - JobA.Row(index, Dimension) / (float)(Dimension - 1);
                float height = Heights[index] * MaxHeight;
                var grade = new CityGrade();
                for (int i = 0; i < Cities.Length; i++)
                    grade.Include(Cities[i], x, y);
                Heights[index] = grade.Apply(height, Beach) / MaxHeight;
            }
        }

        const float cityRadius = 3.2f;

        void FindNearbyCities(float x, float y, float padding)
        {
            nearbyCities.Clear();
            var reader = DaggerfallUnity.Instance.ContentReader;
            float radius = cityRadius + padding;
            for (int cy = Mathf.Max(0, Mathf.CeilToInt(y - radius + 0.5f));
                cy <= Mathf.Min(MapsFile.MaxMapPixelY, Mathf.FloorToInt(y + radius + 0.5f)); cy++)
            for (int cx = Mathf.Max(0, Mathf.CeilToInt(x - radius - 0.5f));
                cx <= Mathf.Min(MapsFile.MaxMapPixelX, Mathf.FloorToInt(x + radius - 0.5f)); cx++)
            {
                float dx = cx + 0.5f - x, dy = cy - 0.5f - y;
                if (dx * dx + dy * dy >= radius * radius)
                    continue;
                if (!reader.HasLocation(cx, cy, out var summary) || summary.LocationType != DFRegion.LocationTypes.TownCity)
                    continue;
                var key = new Vector2Int(cx, cy);
                if (!cityPlatforms.TryGetValue(key, out var city))
                {
                    float level = (StockCorner(cx, cy) + StockCorner(cx + 1, cy) +
                        StockCorner(cx, cy - 1) + StockCorner(cx + 1, cy - 1)) * 0.25f;
                    var woods = reader.WoodsFileReader;
                    float nearbyLevel = 0f;
                    for (int offsetY = -1; offsetY <= 1; offsetY++)
                    for (int offsetX = -1; offsetX <= 1; offsetX++)
                        nearbyLevel += Mathf.Max(BeachElevation, woods.GetHeightMapValue(cx + offsetX, cy + offsetY) * 8f);
                    level = Mathf.Lerp(level, nearbyLevel / 9f, 0.42f);
                    cityPlatforms.Add(key, city = new Vector3(cx + 0.5f, cy - 0.5f, level));
                }
                nearbyCities.Add(city);
            }
        }

        struct CityGrade
        {
            float strongest, sum, weightedHeight;

            public void Include(Vector3 city, float x, float y)
            {
                float dx = x - city.x, dy = y - city.y;
                float range = dx * dx + dy * dy;
                if (range >= cityRadius * cityRadius)
                    return;
                float weight = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.93f, cityRadius, Mathf.Sqrt(range)));
                strongest = Mathf.Max(strongest, weight);
                float contribution = weight * weight * weight;
                sum += contribution;
                weightedHeight += contribution * city.z;
            }

            public float Apply(float height, float beach)
            {
                if (sum <= 0f || height <= beach)
                    return height;
                float coastal = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(beach, beach + 24f, height));
                return Mathf.Lerp(height, Mathf.Max(beach, weightedHeight / sum), strongest * coastal);
            }
        }

        struct ShapeTerrain : IJobParallelFor
        {
            public NativeArray<float> Samples;
            public int Dimension, X, Y;
            public float MaxHeight, Ocean, Beach, Relief;
            public Vector4 Mountains,Folds;

            public void Execute(int index)
            {
                // Match DefaultTerrainSampler's flattened heightmap layout.
                float u = JobA.Col(index, Dimension) / (float)(Dimension - 1);
                float v = JobA.Row(index, Dimension) / (float)(Dimension - 1);
                float height = Samples[index] * MaxHeight;
                float mountains = Mathf.Lerp(Mathf.Lerp(Mountains.x, Mountains.y, u),
                    Mathf.Lerp(Mountains.z, Mountains.w, u), v);
                Samples[index] = Mathf.Clamp01(Shape(X + u, Y - v, height, Ocean, Beach, mountains, Relief, MaxHeight, Interpolate(Folds,u,v)) / MaxHeight);
            }
        }

        static float Shape(float x, float y, float height, float ocean, float beach, float mountains, float strength, float ceiling, float foldsMask=0)
        {
            if (strength <= 0f || height <= beach)
                return height;
            // Keep the sea floor and coastal strip at their stock elevations.
            float land = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(beach, beach + 45f, height));
            float upland = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(85f, 520f, height));
            float warpX = Mathf.PerlinNoise(x * 0.019f + 32f, y * 0.019f + 11f) - 0.5f;
            float warpY = Mathf.PerlinNoise(x * 0.021f + 42f, y * 0.021f + 73f) - 0.5f;
            float folded = Mathf.Abs(2f * Mathf.PerlinNoise(x * 0.034f + warpX, y * 0.028f + warpY) - 1f);
            float valley = 1f - Mathf.SmoothStep(0f, 1f, folded / Mathf.Lerp(0.13f, 0.23f, upland));
            float ridge = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.23f, 0.72f, folded));
            float hills = Mathf.PerlinNoise(x * 0.22f + 7f, y * 0.22f + 23f) - 0.5f;
            float gullies = valley * valley * Mathf.PerlinNoise(x * 0.63f + 52f, y * 0.63f + 18f);
            float change = hills * Mathf.Lerp(25f, 130f, upland) -
                valley * Mathf.Lerp(9f, 55f, upland) - gullies * upland * 20f +
                ridge * upland * 100f;
            float summit = Mathf.Pow(ridge, 1.45f);
            change += mountains * (ridge * 120f + summit * 230f + hills * 185f - valley * 95f);
            // Use the same feathered region weight for routing, native
            // terrain and Horizon. Zero still leaves the stock surface intact.
            strength *= Mathf.Lerp(1f, 1.45f, mountains);
            change *= strength;
            if (strength > 1f)
            {
                float extra = strength - 1f;
                float rolling = Mathf.PerlinNoise(x * .38f + warpY + 53f, y * .38f + warpX + 17f);
                float crags = Mathf.Abs(2f * Mathf.PerlinNoise(x * .51f + 91f, y * .51f + 31f) - 1f);
                float folds = rolling * Mathf.Lerp(42f, 115f, upland) +
                    mountains * (rolling * 95f + crags * (55f + ridge * 85f));
                change += extra * folds;
            }
            // Warped, anisotropic ridges. Secondary spurs follow the same
            // bedding direction, with finer broken rock on exposed slopes.
            float exposed=foldsMask*mountains*upland;
            if(exposed>0)
            {
                float a=x*.81f+y*.59f+1.4f*hills;
                float b=y*.81f-x*.59f+warpX;
                float fault=Mathf.PerlinNoise(a*.56f+42,b*.24f+71)-.5f;
                a+=fault*.8f;
                float ridge1=1-Mathf.Abs(2*Mathf.PerlinNoise(a*1.14f+18,b*.46f+58)-1);
                float ridge2=1-Mathf.Abs(2*Mathf.PerlinNoise(a*2.7f+35,b*1.35f+27)-1);
                float rock=Mathf.PerlinNoise(a*6.8f+79,b*4.1f+12)-.5f;
                change+=exposed*Mathf.Min(strength,2.4f)*
                    (48*(ridge1*ridge1-.56f)+22*(ridge2-.72f)+13*rock);
            }
            // Compress extreme summits smoothly instead of clipping to a flat top.
            if (strength > 1f)
            {
                float gain = Mathf.Max(0f, strength - 2f);
                float detail = Mathf.PerlinNoise(x * .91f + warpY, y * .91f + warpX) - .5f;
                change += gain * detail * (24f + 84f * mountains);
                float room = Mathf.Max(.001f, change > 0 ? ceiling - height : height - beach);
                float knee = room * Mathf.Lerp(.98f, .62f, Mathf.Clamp01(strength - 1f));
                float above = Mathf.Abs(change) - knee;
                if (above > 0f)
                    change = Mathf.Sign(change) * (knee + above / (1f + above / (room - knee)));
            }
            // Carving inland cannot create new ocean tiles.
            return Mathf.Max(Mathf.Min(height, beach), height + land * change);
        }

        float HorizonBasin(float x,float y)
        {
            if(basin==null || x<0 || y<0 || x>MapsFile.MaxMapPixelX || y>MapsFile.MaxMapPixelY) return -1;
            // Keep Horizon's interpolation in the transition to stock land.
            float gx=x*Grid,gy=y*Grid;
            int n=(int)gx+W*(int)gy;
            if(gx==(int)gx && gy==(int)gy && basin[n].y==1) return basin[n].x;
            return -1;
        }

        float SampleHorizon(float x, float y)
        {
            var corner = new Vector2Int(Mathf.RoundToInt(x), Mathf.RoundToInt(y));
            float height;
            if (cornerHeights.TryGetValue(corner, out height))
                return height;

            if(Rivers==this && channels==null) BuildDrainage();
            if(external!=null)
            {
                height=BasinHeight(new Vector2(corner.x,corner.y),
                    mountainHeight!=null ? MountainSample(StockCorner(corner.x,corner.y),corner.x,corner.y,0,0) :
                    Mathf.Max(OceanElevation,DaggerfallUnity.Instance.ContentReader.WoodsFileReader
                        .GetHeightMapValue(corner.x-1,corner.y)*MeanTerrainHeightScale));
                cornerHeights.Add(corner,height);
                return height;
            }
            float stock = StockCorner(corner.x, corner.y);
            height = Mathf.Min(MaxTerrainHeight, Shape(corner.x, corner.y, stock, OceanElevation, BeachElevation,
                MountainWeight(corner.x, corner.y), relief, MaxTerrainHeight,FoldMask(corner.x,corner.y)));
            FindNearbyCities(corner.x, corner.y, 0f);
            var grade = new CityGrade();
            foreach (var city in nearbyCities)
                grade.Include(city, corner.x, corner.y);
            height = grade.Apply(height, BeachElevation);
            height=BasinHeight(new Vector2(corner.x,corner.y),height);
            cornerHeights.Add(corner, height);
            return height;
        }

        // Regional map resolution. Avoid generating a full heightmap per map pixel.
        internal float ReliefHeight(int x,int y,float stock)
        {
            return RoutingHeight(x,y,stock,.5f);
        }

        float RoutingHeight(int x,int y,float stock,float offset)
        {
            if (stock<=BeachElevation) return stock;
            int a=x/4*4,b=y/4*4;
            float u=(x-a)*.25f,v=(y-b)*.25f;
            float mountain=Mathf.Lerp(Mathf.Lerp(MountainWeight(a,b),MountainWeight(a+4,b),u),
                Mathf.Lerp(MountainWeight(a,b+4),MountainWeight(a+4,b+4),u),v);
            return Shape(x+offset,y-offset,stock,OceanElevation,BeachElevation,
                mountain,relief,MaxTerrainHeight);
        }

        float MountainWeight(int x, int y)
        {
            var point = new Vector2Int(x, y);
            if (mountainWeights.TryGetValue(point, out float weight))
                return weight;
            var maps = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            int wrothgar = maps.GetRegionIndex("Wrothgarian Mountains") + 128;
            int dragontail = maps.GetRegionIndex("Dragontail Mountains") + 128;
            int hits = 0;
            for (int dy = -3; dy <= 3; dy++)
            for (int dx = -3; dx <= 3; dx++)
            {
                int px = Mathf.Clamp(x + dx, 0, MapsFile.MaxMapPixelX);
                int py = Mathf.Clamp(y + dy, 0, MapsFile.MaxMapPixelY);
                int region = maps.GetPoliticIndex(px, py);
                if (region == wrothgar || region == dragontail)
                    hits++;
            }
            weight = Mathf.SmoothStep(0f, 1f, hits / 49f);
            mountainWeights.Add(point, weight);
            return weight;
        }

        float StockCorner(int x, int y)
        {
            var woods = DaggerfallUnity.Instance.ContentReader.WoodsFileReader;
            // At row and column zero, DFU's cubic interpolators select source sample one.
            int fineX = x * (HeightmapDimension - 1);
            int fineY = (MapsFile.MaxMapPixelY - y) * (HeightmapDimension - 1);
            float low = TerrainHelper.GetNoise(fineX, fineY, 0.3f, 0.5f, 0.5f, 1);
            float high = TerrainHelper.GetNoise(fineX, fineY, 0.9f, 0.5f, 0.5f, 1);
            float stock = woods.GetHeightMapValue(x - 1, y) * 8f +
                woods.GetLargeMapData(x - 1, y)[2, 2] * 4f + low * high * 10f;
            return Mathf.Clamp(stock, OceanElevation, MaxTerrainHeight);
        }

        // A map pixel covers [x,x+1] by [y-1,y]. Include the final row and
        // column of corners so a boundary outlet really meets the world edge.
        const int Grid=4;
        const int W=MapsFile.MaxMapPixelX*Grid+1, H=MapsFile.MaxMapPixelY*Grid+1;
        const int Count=W*H;
        float[] bendX,bendY;
        byte[] clearance;
        Vector2 Corner(int n)
        {
            int x=n%W,y=n/W;
            if(clearance==null || clearance[n]==0) return new Vector2(x,y)/Grid;
            float limit=clearance[n]*.34f;
            // Keep the grid continuous near fixed coasts and locations.
            float a=bendX[y],b=bendY[x];
            float scale=limit/Mathf.Sqrt(limit*limit+a*a+b*b);
            return new Vector2(x+a*scale,y+b*scale)/Grid;
        }

        // Break the eight compass directions of the routing lattice. The
        // samples move across the existing terrain, never the other way round.
        void BendGrid(float[] ground)
        {
            clearance=new byte[Count];
            bendX=new float[H];bendY=new float[W];
            for(int y=0;y<H;y++)
                bendX[y]=3.1f*Mathf.Sin(.154f*y+1.1f*Mathf.Sin(.041f*y))+.93f*Mathf.Sin(.285f*y+2);
            for(int x=0;x<W;x++)
                bendY[x]=3.4f*Mathf.Sin(.141f*x+1.2f*Mathf.Sin(.034f*x))+.84f*Mathf.Sin(.319f*x+4);
            for(int n=W;n<Count-W;n++)
                if(n%W!=0 && n%W!=W-1 && basin[n].y==1 && ground[n]>OceanElevation)
                    clearance[n]=(byte)Math.Min(18,1+Math.Min(clearance[n-W],clearance[n-1]));
            for(int n=Count-W-1;n>=W;n--)
                clearance[n]=(byte)Math.Min(clearance[n],1+Math.Min(clearance[n+W],clearance[n+1]));
            for(int n=0;n<Count;n++)
                if(clearance[n]!=0) ground[n]=ValleyHeight(Corner(n));
        }

        // Separable low pass over the whole watershed before selecting rivers.
        // Each pass has constant cost per node regardless of the radius.
        static void Smooth(float[] input,float[] output,int lines,int length,int stride,int pitch,int radius=23)
        {
            for(int line=0;line<lines;line++)
            {
                int start=line*pitch;
                double sum=0;
                for(int i=-radius;i<radius;i++) sum+=input[start+Math.Max(0,i)*stride];
                for(int i=0;i<length;i++)
                {
                    sum+=input[start+Math.Min(length-1,i+radius)*stride];
                    output[start+i*stride]=(float)(sum/(2*radius+1));
                    sum-=input[start+Math.Max(0,i-radius)*stride];
                }
            }
        }

        // Retain original ridges and local detail outside river valleys.
        // Leave the entire interpolation stencil around each reach intact.
        void LimitBasins()
        {
            var weights=new float[Count];
            const int radius=16;
            for(int n=0;n<Count;n++)
            {
                if(channels[n]==null) continue;
                Vector2 centre=Corner(n)*Grid;
                int x=Mathf.RoundToInt(centre.x),y=Mathf.RoundToInt(centre.y);
                for(int j=Math.Max(0,y-radius);j<=Math.Min(H-1,y+radius);j++)
                for(int i=Math.Max(0,x-radius);i<=Math.Min(W-1,x+radius);i++)
                {
                    float distance=Mathf.Sqrt((x-i)*(x-i)+(y-j)*(y-j));
                    weights[i+j*W]=Mathf.Max(weights[i+j*W],Mathf.SmoothStep(0,1,(radius-distance)/(radius-4)));
                }
            }
            for(int n=0;n<Count;n++) basin[n].y*=weights[n];
        }

        // Displace the regional height field before routing, so long bends
        // are shared by valleys and streams. This never reads a river path.
        static float BroadRelief(float[] low,int x,int y)
        {
            float u=x*.027f,v=y*.027f;
            float dx=21*(Mathf.PerlinNoise(u+38,v+12)-.5f)+
                3*(Mathf.PerlinNoise(u*2.7f+31,v*2.7f+67)-.5f);
            float dy=21*(Mathf.PerlinNoise(u+73,v+54)-.5f)+
                3*(Mathf.PerlinNoise(u*2.7f+83,v*2.7f+19)-.5f);
            float px=Mathf.Clamp(x+dx,0,W-1),py=Mathf.Clamp(y+dy,0,H-1);
            int i=Math.Min(W-2,(int)px),j=Math.Min(H-2,(int)py),n=i+j*W;
            return Mathf.Lerp(Mathf.Lerp(low[n],low[n+1],px-i),
                Mathf.Lerp(low[n+W],low[n+W+1],px-i),py-j);
        }

        // Approximate distance to the connected ocean in routing cells.
        // Inland lakes and closed depressions must not attract river mouths.
        static float[] DistanceToSea(bool[] ocean)
        {
            var d=new float[Count];
            for(int n=0;n<Count;n++)
            {
                if(ocean[n]) continue;
                int x=n%W;
                float r=x>0 ? d[n-1]+1 : W+H;
                if(n>=W)
                {
                    r=Math.Min(r,d[n-W]+1);
                    if(x>0) r=Math.Min(r,d[n-W-1]+1.414214f);
                    if(x<W-1) r=Math.Min(r,d[n-W+1]+1.414214f);
                }
                d[n]=r;
            }
            for(int n=Count-1;n>=0;n--)
            {
                if(ocean[n]) continue;
                int x=n%W;
                float r=d[n];
                if(x<W-1) r=Math.Min(r,d[n+1]+1);
                if(n<Count-W)
                {
                    r=Math.Min(r,d[n+W]+1);
                    if(x>0) r=Math.Min(r,d[n+W-1]+1.414214f);
                    if(x<W-1) r=Math.Min(r,d[n+W+1]+1.414214f);
                }
                d[n]=r;
            }
            return d;
        }

        void PlanBasins(float[] ground,bool[] sites,float[] seaDistance)
        {
            float[] low=(float[])ground.Clone(),temp=new float[Count];
            for(int pass=0;pass<3;pass++)
            {
                Smooth(low,temp,H,W,1,W);
                Smooth(temp,low,W,H,W,1);
            }
            // Preserve local folds while following the regional gradient
            // across divides created by small-scale terrain noise.
            var regional=new float[Count];
            Smooth(low,temp,H,W,1,W,64);
            Smooth(temp,regional,W,H,W,1,64);
            Smooth(regional,temp,H,W,1,W,64);
            Smooth(temp,regional,W,H,W,1,64);
            for(int n=0;n<Count;n++)
                low[n]=Mathf.Lerp(low[n],regional[n],.69f);
            // Filter a signed coastline before interpolating the final
            // heights. A flat, clamped ocean produces right angles wherever
            // the four corners of a single lattice cell first meet land.
            for(int n=0;n<Count;n++) regional[n]=seaDistance[n]==0 ? -1 : 1;
            Smooth(regional,temp,H,W,1,W,2);
            Smooth(temp,regional,W,H,W,1,2);
            Smooth(regional,temp,H,W,1,W,1);
            Smooth(temp,regional,W,H,W,1,1);
            basin=new Vector2[Count];
            for(int n=0;n<Count;n++)
            {
                float h=ground[n];
                float d=seaDistance[n];
                float influence=d==0 ? 0 : Mathf.SmoothStep(0,1,(h-BeachElevation)/12f);
                float z=influence>0 ? BroadRelief(low,n%W,n/W) : h;
                if(d<30)
                {
                    // Let the last stretch run below the sea plane, where
                    // the sea renderer takes over without a second bank.
                    float contour=regional[n];
                    float shore=OceanElevation+Mathf.Min(1.7f,Mathf.Max(.45f,(z-OceanElevation)*.006f))*contour;
                    if(d==0)
                    {
                        z=Mathf.Min(OceanElevation-.08f,shore);
                        influence=contour>-.999f ? 1 : 0;
                    }
                    else
                    {
                        float t=d/30;
                        float ramp=t*(.16f+t*(2.68f-1.84f*t));
                        float shelf=Mathf.Lerp(shore,Mathf.Max(BeachElevation,z),ramp);
                        z=Mathf.Min(z,shelf);
                        if(z<h) influence=Mathf.Max(influence,1-Mathf.SmoothStep(0,1,(d-2)/8));
                    }
                }
                basin[n]=new Vector2(Mathf.Max(OceanElevation-2,z),influence);
            }
            // Protect the complete location tile, including shared edges.
            // Feather back to the regional surface outside its footprint.
            for(int y=Grid;y<H;y+=Grid)
            for(int x=0;x<W-1;x+=Grid)
            {
                if(!sites[x+1+(y-1)*W]) continue;
                for(int j=Math.Max(0,y-Grid-Grid);j<=Math.Min(H-1,y+Grid);j++)
                for(int i=Math.Max(0,x-Grid);i<=Math.Min(W-1,x+Grid+Grid);i++)
                {
                    int dx=Math.Max(0,Math.Max(x-i,i-x-Grid)),dy=Math.Max(0,Math.Max(j-y,y-Grid-j));
                    int n=i+j*W;
                    basin[n].y=Mathf.Min(basin[n].y,Mathf.SmoothStep(0,1,Mathf.Sqrt(dx*dx+dy*dy)/Grid));
                    if(dx==0 && dy==0) sites[n]=true;
                }
            }
            for(int n=0;n<Count;n++) ground[n]=Mathf.Lerp(ground[n],basin[n].x,basin[n].y);
        }

        // Cache final heights and the actual sampled paths as a single unit.
        // Never reuse a network with a different world or location layout.
        string CacheKey()
        {
            var root=DaggerfallUnity.Instance.Arena2Path;
            // POLITIC.PAK can also be edited in memory by other mods.
            var maps=DaggerfallUnity.Instance.ContentReader.MapFileReader;
            long regionStamp=0;
            for(int y=0;y<MapsFile.MaxMapPixelY;y++)
            for(int x=0;x<MapsFile.MaxMapPixelX;x++)
                regionStamp=unchecked(regionStamp*31+maps.GetPoliticIndex(x,y));
            uint terrainStamp=0;
            if(external!=null)
            {
                terrainStamp=2166136261;
                foreach(byte value in DaggerfallUnity.Instance.ContentReader.WoodsFileReader.Buffer)
                    terrainStamp=unchecked((terrainStamp^value)*16777619);
            }
            string key=FormattableString.Invariant($"{Version}/{regionStamp}/{W}/{H}/{Steps}/{relief:R}/{threshold}/{widthScale:R}/{locationStamp}/{MaxTerrainHeight:R}/{Application.unityVersion}");
            if(RegionalRoads.OutcropStamp!=0) key+="/peaks2/"+RegionalRoads.OutcropStamp;
            if(mountainHeight!=null)
                key+=FormattableString.Invariant($"/MountainsAndHills/1/{external.Version}/{terrainStamp}/{OceanElevation:R}/{HeightmapDimension}");
            else if(external!=null) key+=FormattableString.Invariant($"/WoD/{external.Version}/{terrainStamp}/{OceanElevation:R}/{MeanTerrainHeightScale:R}");
            foreach(string name in new[]{"WOODS.WLD","POLITIC.PAK","MAPS.BSA"})
            {
                var info=new FileInfo(Path.Combine(root,name));
                if(!info.Exists) return null;
                key+="/"+info.FullName+"/"+info.Length+"/"+info.LastWriteTimeUtc.Ticks;
            }
            return key;
        }

        static string CacheFile => Path.Combine(Application.persistentDataPath,"IliacLands.rivers");
        bool RestoreNetwork(string key)
        {
            if(key==null || !File.Exists(CacheFile)) return false;
            using(var file=new FileStream(CacheFile,FileMode.Open,FileAccess.Read,FileShare.Read,65536))
            using(var reader=new BinaryReader(file))
            {
                if(reader.ReadString()!=key) return false;
                var heights=new Vector2[Count];
                var routes=new Vector4[Count][];
                int last=-1;
                for(int n=reader.ReadInt32();n!=-1;n=reader.ReadInt32())
                {
                    if(n<=last || n>=Count) throw new InvalidDataException();
                    float h=reader.ReadSingle(),w=reader.ReadSingle();
                    if(!(h>=OceanElevation-2 && h<=MaxTerrainHeight && w>=0 && w<=1)) throw new InvalidDataException();
                    heights[n]=new Vector2(h,w);
                    last=n;
                }
                last=-1;
                for(int n=reader.ReadInt32();n!=-1;n=reader.ReadInt32())
                {
                    if(n<=last || n>=Count) throw new InvalidDataException();
                    var line=new Vector4[Steps+1];
                    for(int i=0;i<=Steps;i++)
                    {
                        var v=new Vector4(reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle());
                        if(!(v.x>=0 && v.x<=MapsFile.MaxMapPixelX && v.y>=0 && v.y<=MapsFile.MaxMapPixelY &&
                             v.z>0 && v.z<=.1f && v.w>=OceanElevation && v.w<=MaxTerrainHeight &&
                             (i==0 || v.w<=line[i-1].w))) throw new InvalidDataException();
                        line[i]=v;
                    }
                    routes[n]=line;
                    last=n;
                }
                if(reader.ReadInt32()!=Version || file.Position!=file.Length) throw new InvalidDataException();
                basin=heights;
                channels=routes;
                return true;
            }
        }

        bool TouchesBasin(int n)
        {
            for(int y=Math.Max(0,n/W-1);y<=Math.Min(H-1,n/W+1);y++)
            for(int x=Math.Max(0,n%W-1);x<=Math.Min(W-1,n%W+1);x++)
                if(basin[x+y*W].y>0) return true;
            return false;
        }

        void SaveNetwork(string key)
        {
            string temp=CacheFile+".tmp";
            using(var file=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None,65536))
            using(var writer=new BinaryWriter(file))
            {
                writer.Write(key);
                for(int n=0;n<Count;n++)
                {
                    var v=basin[n];
                    // A zero-weight neighbour still contributes elevation
                    // to the bilinear interpolation along the transition.
                    if(v.y<=0 && !TouchesBasin(n)) continue;
                    writer.Write(n);writer.Write(v.x);writer.Write(v.y);
                }
                writer.Write(-1);
                for(int n=0;n<Count;n++)
                {
                    if(channels[n]==null) continue;
                    writer.Write(n);
                    foreach(var v in channels[n])
                    {
                        writer.Write(v.x);writer.Write(v.y);writer.Write(v.z);writer.Write(v.w);
                    }
                }
                writer.Write(-1);writer.Write(Version);
            }
            if(File.Exists(CacheFile)) File.Replace(temp,CacheFile,null);
            else File.Move(temp,CacheFile);
        }

        void BuildDrainage()
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            ReadLocations();
            string key=null;
            try
            {
                if(Rivers==this) key=CacheKey();
                if(RestoreNetwork(key))
                {
                    nearCity=null;
                    Debug.Log($"[Lands: Rivers] Cache loaded in {timer.ElapsedMilliseconds} ms");
                    return;
                }
            }
            catch(Exception e) { Debug.LogWarning("[Lands: Rivers] Cache unavailable. "+e.Message); }
            GenerateNetwork();
            Debug.Log($"[Lands: Rivers] Generated in {timer.ElapsedMilliseconds} ms");
            if(key==null) return;
            try
            {
                SaveNetwork(key);
                Debug.Log($"[Lands: Rivers] Saved, total {timer.ElapsedMilliseconds} ms");
            }
            catch(Exception e) { Debug.LogWarning("[Lands: Rivers] Cache write failed. "+e.Message); }
        }

        void GenerateNetwork()
        {
            var reader=DaggerfallUnity.Instance.ContentReader;
            if(external==null || mountainHeight!=null) ReadRelief();
            var ground=new float[Count];
            var sites=new bool[Count];
            var order=new int[Count];
            var ocean=new bool[Count];
            var seen=new bool[Count];
            for (int y=0;y<H;y+=Grid)
            for (int x=0;x<W;x+=Grid)
            {
                bool site=x<W-1 && y>0 && reader.HasLocation(x/Grid,y/Grid,out var location);
                for (int j=0;j<Grid && j<=y;j++)
                for (int i=0;i<Grid && x+i<W;i++)
                {
                    int n=x+i+(y-j)*W;
                    sites[n]=site && i>0 && j>0;
                    ground[n]=ValleyHeight(Corner(n));
                }
            }

            // Only the largest connected body of sea-level terrain is marine.
            int largest=0;
            int[] sides={1,-1,W,-W};
            for (int n=0;n<Count;n++)
            {
                if (seen[n] || ground[n]>OceanElevation) continue;
                order[0]=n;
                seen[n]=true;
                int end=1;
                for (int i=0;i<end;i++)
                foreach (int d in sides)
                {
                    int k=order[i]+d;
                    if (k<0 || k>=Count || Math.Abs(k%W-order[i]%W)>1 ||
                        seen[k] || ground[k]>OceanElevation) continue;
                    seen[k]=true;
                    order[end++]=k;
                }
                if (end<=largest) continue;
                Array.Clear(ocean,0,Count);
                for (int i=0;i<end;i++) ocean[order[i]]=true;
                largest=end;
            }

            var seaDistance=DistanceToSea(ocean);
            if(Rivers==this)
            {
                PlanBasins(ground,sites,seaDistance);
                for(int n=0;n<Count;n++)
                    if(ground[n]<=OceanElevation && seaDistance[n]<=2 && !sites[n]) ocean[n]=true;
                BendGrid(ground);
            }
            Route(ground,ocean,sites,order,seaDistance);
        }
    }
}
