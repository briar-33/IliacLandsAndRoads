using System.Collections;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using UnityEngine;
using Action = DaggerfallWorkshop.Game.InputManager.Actions;

namespace IliacLandsAndRoads
{
    internal sealed class RoadTravel : MonoBehaviour
    {
        const float side = RegionalRoads.Side;
        const float units = MapsFile.WorldMapTerrainDim * MeshReader.GlobalScale / side;
        readonly List<Vector2Int> route = new List<Vector2Int>();
        readonly List<Vector2> path = new List<Vector2>();
        DaggerfallTravelPopUp popup;
        IEnumerator planning;
        Vector2Int goal, origin;
        Vector2 lastProgress;
        int segment, waypoint;
        float turning, stalled, waiting;
        bool active, blocked;

        void OnEnable() { SaveLoadManager.OnStartLoad += Loading; }
        void OnDisable()
        {
            SaveLoadManager.OnStartLoad -= Loading;
            Stop(null);
        }
        void Loading(SaveData_v1 data) { Stop(null); }

        void Stop(string message)
        {
            if (active && InputManager.Instance != null)
                InputManager.Instance.ToggleAutorun = false;
            planning = null;
            active = false;
            route.Clear();
            path.Clear();
            if (message != null) DaggerfallUI.AddHUDText(message);
        }

        static bool Position(out Vector2Int pixel, out Vector2 local)
        {
            pixel = default;
            local = default;
            var game = GameManager.Instance;
            var world = game.StreamingWorld;
            if (!world || !world.IsReady || game.IsPlayerInside || !world.PlayerTerrainTransform) return false;
            pixel = new Vector2Int(world.MapPixelX, world.MapPixelY);
            var delta = game.PlayerObject.transform.position - world.PlayerTerrainTransform.position;
            local = new Vector2(delta.x, delta.z) / units;
            return true;
        }

        void Begin(BaseScreenComponent sender, Vector2 mouse)
        {
            if (active || DaggerfallUI.UIManager.TopWindow != popup || popup.TravelWindow == null) return;
            if (!Position(out origin, out var local) || !RegionalRoads.OnRoad(origin, local))
            {
                DaggerfallUI.MessageBox("Stand on a road before starting Real Time Travel.");
                return;
            }
            goal = new Vector2Int(popup.EndPos.X, popup.EndPos.Y);
            lastProgress = local;
            stalled = turning = waiting = 0;
            segment = waypoint = 0;
            active = true;
            planning = RegionalRoads.Plan(origin, goal, route);
            InputManager.Instance.ToggleAutorun = false;
            DaggerfallUI.UIManager.PopWindow();
            popup.TravelWindow.CloseTravelWindows(true);
            DaggerfallUI.AddHUDText("Finding a road route...");
        }

        static bool Manual(InputManager input)
        {
            return input.HasAction(Action.MoveForwards) || input.HasAction(Action.MoveBackwards) ||
                input.HasAction(Action.MoveLeft) || input.HasAction(Action.MoveRight) ||
                input.HasAction(Action.TurnLeft) || input.HasAction(Action.TurnRight) ||
                input.HasAction(Action.Jump) || input.HasAction(Action.AutoRun) ||
                input.HasAction(Action.Crouch) || input.HasAction(Action.Run) ||
                input.MouseX * input.MouseX + input.MouseY * input.MouseY >= 2.25f;
        }

        void Update()
        {
            if (!DaggerfallUI.HasInstance || DaggerfallUI.UIManager == null) return;
            var top = DaggerfallUI.UIManager.TopWindow;
            if (top is DaggerfallTravelMapWindow map && map.IsSetup)
                RoadMap.Attach(map);
            var window = top as DaggerfallTravelPopUp;
            if (window == null || !window.IsSetup || window == popup) return;
            // Attach to the native popup or a subclass (including QoL), without replacing it.
            popup = window;
            var button = DaggerfallUI.AddButton(new Rect(92, 146, 136, 14), window.NativePanel);
            button.Label.Text = "Real Time Travel";
            button.BackgroundColor = new Color(0f, 0f, 0f, .65f);
            button.OnMouseClick += Begin;
        }

        void LateUpdate()
        {
            // Standalone Lands can render river water without Horizon.
            if(LandsTerrain.Rivers!=null && GameManager.HasInstance && Shader.GetGlobalFloat("_IliacHasWaterSettings")==0)
            {
                var weather=GameManager.Instance.WeatherManager;
                bool clear=weather && weather.PlayerWeather &&
                    weather.PlayerWeather.WeatherType==DaggerfallWorkshop.Game.Weather.WeatherType.Sunny &&
                    !DaggerfallUnity.Instance.WorldTime.Now.IsNight;
                var manager=GameManager.Instance.SunlightManager;
                Light sun=manager ? manager.GetComponent<Light>() : RenderSettings.sun;
                Vector4 ray=Vector4.zero;
                if(clear && sun && sun.isActiveAndEnabled && sun.type==LightType.Directional)
                {
                    Vector3 dir=-sun.transform.forward;
                    ray=new Vector4(dir.x,dir.y,dir.z,Mathf.Clamp(sun.intensity,0,1.5f));
                    Shader.SetGlobalVector("_IliacSunTint",sun.color);
                }
                Shader.SetGlobalVector("_IliacSunRay",ray);
                Shader.SetGlobalFloat("_IliacDirectSun",clear ? 1f : 0f);
            }
            if (!active) return;
            try { Tick(); }
            catch (System.Exception ex)
            {
                Stop("Road travel interrupted.");
                Debug.LogException(ex);
            }
        }

        void Tick()
        {
            var game = GameManager.Instance;
            if (!game.IsPlayingGame() || !game.IsPlayerOnHUD)
            {
                if (planning != null && (waiting += Time.unscaledDeltaTime) < .5f) return;
                Stop(null);
                return;
            }
            var input = InputManager.Instance;
            // DFU applies its normal movement acceleration and friction in Update.
            // Renew forward motion only while aligned, never force a run or move the transform.
            input.ToggleAutorun = false;
            if (Manual(input) || game.PlayerDeath.DeathInProgress || game.PlayerMotor.IsSwimming ||
                game.PlayerMotor.IsClimbing || game.PlayerMotor.IsLevitating ||
                !Position(out var pixel, out var local))
            {
                Stop("Real Time Travel cancelled.");
                return;
            }

            // Express positions in tiles relative to the starting map pixel. This survives
            // DFU recentering the world and avoids accumulating floating-point drift.
            Vector2 position = local + Offset(pixel, origin);
            if (planning != null)
            {
                if (planning.MoveNext()) return;
                planning = null;
                if (route.Count == 0 || pixel != origin) { Stop("No road route found."); return; }
                DaggerfallUI.AddHUDText(route[route.Count - 1] == goal ?
                    "Following roads. Move to cancel." : "Following roads to the nearest reachable point.");
                Prepare(position);
            }

            if ((pixel - route[segment]).sqrMagnitude > 2 || (position - lastProgress).sqrMagnitude > 16f)
            {
                Stop("Road route interrupted.");
                return;
            }
            while (waypoint < path.Count && (path[waypoint] - position).sqrMagnitude < .04f)
                waypoint++;
            if (waypoint == path.Count)
            {
                if (blocked) { Stop("Road blocked. Travel stopped."); return; }
                if (segment + 1 == route.Count)
                {
                    Stop(route[segment] == goal ? "Reached the destination by road." : "Reached the closest road.");
                    return;
                }
                segment++;
                Prepare(position);
                if (path.Count == 0) return;
            }

            var look = game.PlayerMouseLook;
            Vector2 delta = path[waypoint] - position;
            // Start looking into the next turn before reaching a tile centre.
            if (waypoint + 1 < path.Count && delta.sqrMagnitude < .64f)
            {
                var ahead = (path[waypoint + 1] - path[waypoint]).normalized;
                delta += ahead * (.8f - delta.magnitude) * .45f;
            }
            float heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            float yaw = Mathf.SmoothDampAngle(look.Yaw, heading, ref turning, .17f, 105f, Time.deltaTime);
            look.SetFacing(yaw, look.Pitch);
            if (Mathf.Abs(Mathf.DeltaAngle(yaw, heading)) < 32f)
                input.ToggleAutorun = true;

            if ((position - lastProgress).sqrMagnitude > .01f)
            {
                lastProgress = position;
                stalled = 0;
            }
            else if ((stalled += Time.deltaTime) > 5f)
                Stop("Cannot move along this road. Travel stopped.");
        }

        static Vector2 Offset(Vector2Int p, Vector2Int reference)
        {
            return new Vector2(p.x - reference.x, reference.y - p.y) * side;
        }

        void Prepare(Vector2 position)
        {
            var pixel = route[segment];
            var offset = Offset(pixel, origin);
            bool final = segment + 1 == route.Count;
            Vector2 target = Vector2.one * (side * .5f) +
                Offset(final ? goal : route[segment + 1], pixel) * (final ? 1f : .5f);
            blocked = !RegionalRoads.Segment(pixel, position - offset, target, final, path);
            for (int i = 0; i < path.Count; ++i) path[i] += offset;
            waypoint = 0;
        }
    }
}
