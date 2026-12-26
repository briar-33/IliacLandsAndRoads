using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DaggerfallWorkshop;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using UnityEngine;

namespace IliacLandsAndRoads
{
    // Attach to the existing regional background below DFU's location dots.
    // No factory override, so the stock map and derived maps use the same layer.
    internal sealed class RoadMap : Panel
    {
        static readonly ConditionalWeakTable<DaggerfallTravelMapWindow, RoadMap> layers =
            new ConditionalWeakTable<DaggerfallTravelMapWindow, RoadMap>();
        static bool visible;

        // DFU 1.1.1 only exposes the region and zoom state to subclasses.
        static FieldInfo Field<T>(string name)
        {
            var field = typeof(DaggerfallTravelMapWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field != null && field.FieldType == typeof(T) ? field : null;
        }
        static readonly FieldInfo background = Field<Panel>("regionTextureOverlayPanel");
        static readonly FieldInfo region = Field<int>("selectedRegion");
        static readonly FieldInfo names = Field<string[]>("selectedRegionMapNames");
        static readonly FieldInfo index = Field<int>("mapIndex");
        static readonly FieldInfo offsets = Field<Dictionary<string, Vector2>>("offsetLookup");
        static readonly FieldInfo zoomed = Field<bool>("zoom");
        static readonly FieldInfo factor = Field<int>("zoomfactor");
        static readonly FieldInfo crop = Field<Vector2>("zoomOffset");
        static bool unsupported;

        readonly DaggerfallTravelMapWindow map;
        readonly Panel panel;
        readonly Button toggle, geography;
        static int display;
        sealed class Page
        {
            public int Region,Index;
            public Texture2D Relief,Rivers;
        }
        static readonly List<Page> pagesCache=new List<Page>();
        static Page GetPage(int regionId,int page)
        {
            Page item=null;
            for(int i=0;i<pagesCache.Count;i++)
            {
                if(pagesCache[i].Region!=regionId || pagesCache[i].Index!=page) continue;
                item=pagesCache[i];
                if(i==0) return item;
                pagesCache.RemoveAt(i);
                break;
            }
            if(item==null) item=new Page {Region=regionId,Index=page};
            pagesCache.Insert(0,item);
            if(pagesCache.Count>5)
            {
                var old=pagesCache[5];
                if(old.Relief) Object.Destroy(old.Relief);
                if(old.Rivers) Object.Destroy(old.Rivers);
                pagesCache.RemoveAt(5);
            }
            return item;
        }
        static readonly string[] labels = { "Lands: Off", "Lands: Rivers", "Lands: Relief", "Lands: Both" };
        bool labelled;
        int cachedRegion = -1;
        List<Vector3[]> paths;

        internal static void Attach(DaggerfallTravelMapWindow window)
        {
            if (unsupported) return;
            if (!layers.TryGetValue(window, out var layer))
            {
                if (background == null || region == null || names == null || index == null ||
                    offsets == null || zoomed == null || factor == null || crop == null)
                {
                    unsupported = true;
                    Debug.LogWarning("[Iliac Bay Enhancements - Lands & Roads] Unsupported travel map fields.");
                    return;
                }
                var parent = background.GetValue(window) as Panel;
                if (parent == null) return;
                layer = new RoadMap(window, parent);
                layers.Add(window, layer);
            }
            layer.toggle.Enabled = layer.panel.Enabled;
            layer.geography.Enabled = layer.panel.Enabled;
            layer.geography.Label.Text = labels[display];
            if (layer.labelled != visible) layer.RefreshLabel();
        }

        RoadMap(DaggerfallTravelMapWindow window, Panel parent)
        {
            map = window;
            panel = parent;
            panel.Components.Add(this);
            // The map canvas starts at y=12 and handles clicks there. Keep both
            // controls in the header, just past the optional quest filter.
            toggle = DaggerfallUI.AddButton(new Rect(63, 0, 29, 6), map.NativePanel);
            geography = DaggerfallUI.AddButton(new Rect(63, 6, 29, 6), map.NativePanel);
            geography.Label.TextScale = .43f;
            geography.Label.Text = labels[display];
            geography.OnMouseClick += (sender,position) =>
            {
                display = LandsTerrain.Rivers==null ? (display==0 ? 2 : 0) : (display+1)%4;
                geography.Label.Text = labels[display];
            };
            toggle.Label.TextScale = .55f;
            toggle.OnMouseClick += (sender, position) =>
            {
                visible = !visible;
                RefreshLabel();
            };
            RefreshLabel();
        }

        void RefreshLabel()
        {
            labelled = visible;
            toggle.Label.Text = visible ? "Roads: On" : "Roads: Off";
        }

        // Cache full pages. Zoom uses the same lower-left crop as DFU.
        internal static Texture2D BuildLayer(Vector2 origin,int regionId,bool water)
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            int zoom = regionId==19 || regionId==61 ? 4 : 1;
            if (regionId==19) origin=origin/4+new Vector2(60,212);
            if (regionId==61) origin=(origin-new Vector2(440,340))/4+new Vector2(440,340);
            int density=water ? 4 : 1;
            int w=320*density,h=160*density;
            var pixels=new Color32[w*h];
            if (water)
            {
                var lines=new List<Vector4>();
                LandsTerrain.Rivers.ExportMap(origin,w/(zoom*density),h/(zoom*density),zoom,lines);
                for (int i=0;i<lines.Count;i+=2)
                {
                    Vector2 a=((Vector2)lines[i]-origin+Vector2.up)*(zoom*density);
                    Vector2 b=((Vector2)lines[i+1]-origin+Vector2.up)*(zoom*density);
                    if (a.x< -6 || a.x>w+6 || a.y< -6 || a.y>h+6) continue;
                    float radius = Mathf.Clamp(1.05f+lines[i].z*18*zoom,1.15f,4);
                    int n=Mathf.Max(1,Mathf.CeilToInt((b-a).magnitude));
                    for (int j=0;j<=n;j++)
                    {
                        Vector2 p=Vector2.Lerp(a,b,j/(float)n);
                        for (int y=Mathf.Max(0,(int)(p.y-radius-1));y<=Mathf.Min(h-1,p.y+radius+1);y++)
                        for (int x=Mathf.Max(0,(int)(p.x-radius-1));x<=Mathf.Min(w-1,p.x+radius+1);x++)
                        {
                            float alpha=Mathf.Clamp01(radius+.5f-Vector2.Distance(p,new Vector2(x+.5f,y+.5f)));
                            int k=x+(h-1-y)*w;
                            if (alpha*245>pixels[k].a) pixels[k]=new Color32(35,145,211,(byte)(alpha*245));
                        }
                    }
                }
            }
            else
            {
                var dfu=DaggerfallUnity.Instance;
                var woods=dfu.ContentReader.WoodsFileReader;
                float sea=dfu.TerrainSampler.OceanElevation;
                var sampler=dfu.TerrainSampler as LandsTerrain;
                int pitch=w/zoom+2;
                var heights=new float[pitch*(h/zoom+2)];
                for(int y=0;y<h/zoom+2;y++)
                for(int x=0;x<pitch;x++)
                {
                    int mx=Mathf.Clamp((int)origin.x+x-1,0,MapsFile.MaxMapPixelX-1);
                    int my=Mathf.Clamp((int)origin.y+y-1,0,MapsFile.MaxMapPixelY-1);
                    float raw=woods.GetHeightMapValue(mx,my)*(dfu.TerrainSampler.GetType().FullName=="Monobelisk.InterestingTerrainSampler" ? dfu.TerrainSampler.MeanTerrainHeightScale : 8f);
                    heights[x+y*pitch]=sampler!=null ? sampler.ReliefHeight(mx,my,raw) : raw;
                }
                for(int y=0;y<h;y++)
                for(int x=0;x<w;x++)
                {
                    int mx=(int)origin.x+x/zoom, my=(int)origin.y+y/zoom;
                    if(mx<0 || my<0 || mx>=MapsFile.MaxMapPixelX || my>=MapsFile.MaxMapPixelY) continue;
                    int k=x/zoom+1+(y/zoom+1)*pitch;
                    float z=heights[k];
                    if(z<=sea) continue;
                    float slope=(heights[k+1]+heights[k+pitch]-heights[k-1]-heights[k-pitch])*.006f;
                    float high=Mathf.InverseLerp(sea,480,z);
                    Color tint=Color.Lerp(new Color(.19f,.38f,.16f),new Color(.44f,.24f,.11f),Mathf.Sqrt(high));
                    tint=Color.Lerp(tint,new Color(.94f,.91f,.8f),Mathf.InverseLerp(380,840,z));
                    tint*=Mathf.Clamp(1+slope,.38f,1.75f);
                    tint.a=.27f+.32f*Mathf.Clamp01(Mathf.Abs(slope)+high);
                    pixels[x+(h-1-y)*w]=tint;
                }
            }
            var tex = new Texture2D(w,h,TextureFormat.RGBA32,false)
                { wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear };
            tex.SetPixels32(pixels);
            tex.Apply(false,true);
            Debug.Log($"[Lands: Map] Region {regionId}, water={water}, layer {timer.ElapsedMilliseconds} ms");
            return tex;
        }

        public override void Draw()
        {
            if ((!visible && display==0) || !panel.Enabled || Event.current.type != EventType.Repaint) return;
            int current = (int)region.GetValue(map);
            int page = (int)index.GetValue(map);
            var pages = names.GetValue(map) as string[];
            var lookup = offsets.GetValue(map) as Dictionary<string, Vector2>;
            if (current < 0 || pages == null || page < 0 || page >= pages.Length ||
                lookup == null || !lookup.TryGetValue(pages[page], out var origin)) return;
            if (visible && current != cachedRegion)
            {
                var timer=System.Diagnostics.Stopwatch.StartNew();
                paths = RegionalRoads.GetRegion(current);
                Debug.Log($"[Lands: Map] Region {current}, roads {timer.ElapsedMilliseconds} ms");
                cachedRegion = current;
            }

            Rect clip = panel.Rectangle;
            int scale = (bool)zoomed.GetValue(map) ? (int)factor.GetValue(map) : 1;
            var offset = (Vector2)crop.GetValue(map);
            Vector2 size = panel.Size, uiScale = panel.LocalScale;
            float height = size.y;
            Vector2 Project(Vector2 pixel)
            {
                // Betony and Cybiades have enlarged maps with different anchors.
                if (current == 19) pixel = (pixel - new Vector2(60, 212)) * 4f;
                else if (current == 61)
                {
                    var anchor = new Vector2(440, 340);
                    pixel = anchor + (pixel - anchor) * 4f;
                }
                Vector2 local = pixel - origin + new Vector2(.5f, .5f);
                if (scale == 1) return local;
                return new Vector2((local.x - offset.x) * scale,
                    (local.y - height + height / scale + offset.y) * scale);
            }
            if (display!=0)
            {
                var layer=GetPage(current,page);
                Rect uv = new Rect(scale==1 ? 0 : offset.x/size.x, scale==1 ? 0 : offset.y/height, 1f/scale, 1f/scale);
                if ((display&2)!=0)
                {
                    if (!layer.Relief) layer.Relief=BuildLayer(origin,current,false);
                    GUI.DrawTextureWithTexCoords(clip,layer.Relief,uv,true);
                }
                if ((display&1)!=0 && LandsTerrain.Rivers!=null)
                {
                    if (!layer.Rivers) layer.Rivers=BuildLayer(origin,current,true);
                    GUI.DrawTextureWithTexCoords(clip,layer.Rivers,uv,true);
                }
            }
            if (!visible) return;
            foreach (var path in paths)
            for (int i = 1; i < path.Length; i++)
            {
                Vector2 a = Project(path[i - 1]);
                Vector2 b = Project(path[i]);
                if (Mathf.Max(a.x, b.x) < -1f || Mathf.Min(a.x, b.x) > size.x + 1f ||
                    Mathf.Max(a.y, b.y) < -1f || Mathf.Min(a.y, b.y) > height + 1f) continue;
                int steps = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(a, b) * 2f));
                float rank = path[i].z;
                float width = rank == 3 ? 0.72f : rank == 2 ? 0.50f : 0.35f;
                Color ink = rank == 3 ? new Color(0.82f, 0.57f, 0.28f) : new Color(0.56f, 0.36f, 0.20f);
                Vector2 extent = Vector2.Scale(new Vector2(width, width), uiScale);
                for (int step = 0; step < steps; step++)
                {
                    Vector2 center = clip.position + Vector2.Scale(Vector2.Lerp(a, b, step / (float)steps), uiScale);
                    var rect = Rect.MinMaxRect(Mathf.Max(clip.xMin, center.x - extent.x * 0.5f),
                        Mathf.Max(clip.yMin, center.y - extent.y * 0.5f),
                        Mathf.Min(clip.xMax, center.x + extent.x * 0.5f),
                        Mathf.Min(clip.yMax, center.y + extent.y * 0.5f));
                    if (rect.width > 0f && rect.height > 0f)
                        GUI.DrawTexture(rect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, ink, 0f, 0f);
                }
            }
        }
    }
}
