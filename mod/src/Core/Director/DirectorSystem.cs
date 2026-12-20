using System;
using System.Collections.Generic;
using ClaudeCity.Core;
using Game;
using Game.Input;
using Game.Rendering;
using Game.SceneFlow;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;

namespace ClaudeCity.Director
{
    /// <summary>A camera move evaluated over normalized time t∈[0,1].</summary>
    public abstract class Shot
    {
        public float Duration = 6f;
        public float Fov = 0;          // 0 = keep
        public bool HideUI;
        public string Kind;
        /// <summary>World position and (pitch, yaw) in degrees at eased time t.</summary>
        public abstract void Eval(float t, out float3 pos, out float pitch, out float yaw);
        public virtual float Ease(float t) => 0.5f - 0.5f * math.cos(math.PI * math.saturate(t));   // ease in-out
    }

    /// <summary>
    /// Claude's camera operator. Three modes:
    ///  - Off: the player has the camera.
    ///  - Follow: the normal gameplay camera glides to frame whatever Claude is working on (UI stays visible).
    ///  - Shot: a scripted cinematic move on the free (cinematic) camera, optionally with the UI hidden.
    /// Runs right before CameraUpdateSystem so every write lands in the same frame.
    /// </summary>
    public sealed partial class DirectorSystem : GameSystemBase
    {
        public static DirectorSystem Instance { get; private set; }
        public enum Mode { Off, Follow, Shot }
        public Mode CurrentMode { get; private set; } = Mode.Off;
        bool m_AutoFollow = true, m_Cinematic = true, m_AutoFilm = false;
        /// <summary>Frame every action automatically (only while the player allows it in the options).</summary>
        public bool AutoFollow { get => m_AutoFollow && Core.Player.FollowBuilds; set => m_AutoFollow = value; }
        /// <summary>Allowed to play cinematic shots between/after actions.</summary>
        public bool Cinematic { get => m_Cinematic && Core.Player.CinematicShots; set => m_Cinematic = value; }
        /// <summary>Film every finished build automatically.</summary>
        public bool AutoFilm { get => m_AutoFilm && Cinematic; set => m_AutoFilm = value; }

        CameraUpdateSystem m_Cam;
        InputBarrier m_CameraBarrier;

        // follow state (gameplay camera)
        float3 m_FollowPivot; float m_FollowZoom = 600, m_FollowYaw, m_FollowPitch = 45;
        bool m_HasFollowTarget;
        public bool Hold;                      // explicit camera_look: keep holding the view
        float m_LastActivity;
        public float FollowSharpness = 2.2f;   // higher = snappier
        float m_IdleYawDrift = 0;              // slow orbit while idle-following for a living shot

        // shot state
        readonly Queue<Shot> m_Shots = new Queue<Shot>();
        Shot m_Shot; float m_ShotStart; bool m_UIHidden;
        public bool ShotPlaying => m_Shot != null || m_Shots.Count > 0;
        public string ShotKind => m_Shot?.Kind;

        [Preserve]
        protected override void OnCreate() { base.OnCreate(); Instance = this; m_Cam = World.GetOrCreateSystemManaged<CameraUpdateSystem>(); }

        // ---------------------------------------------------------------------------------------------
        public void SetFollowTarget(float3 center, float radius, float? yaw = null, float? pitch = null)
        {
            if (!m_HasFollowTarget || CurrentMode != Mode.Follow) SyncFromCamera();
            m_FollowPivot = center;
            m_FollowZoom = math.clamp(radius * 2.4f + 60f, 80f, 6000f);
            if (yaw.HasValue) m_FollowYaw = yaw.Value;
            // working view: high and fairly top-down so viewers see the whole work area
            m_FollowPitch = pitch.HasValue ? math.max(pitch.Value, 50f) : math.clamp(55f + radius / 40f, 55f, 72f);
            m_HasFollowTarget = true;
            m_LastActivity = UnityEngine.Time.realtimeSinceStartup;
            if (CurrentMode == Mode.Off) Enter(Mode.Follow);
        }
        /// <summary>True once the working camera has (nearly) arrived at its follow target.</summary>
        public bool FollowSettled
        {
            get
            {
                var gp = m_Cam?.gamePlayController;
                if (!m_HasFollowTarget || gp == null || CurrentMode != Mode.Follow) return true;
                float3 p = gp.pivot;
                return math.distance(p.xz, m_FollowPivot.xz) < math.max(8f, m_FollowZoom * 0.06f) && math.abs(gp.zoom - m_FollowZoom) < m_FollowZoom * 0.12f
                       && math.abs(DeltaAngle(gp.angle.x, m_FollowYaw)) < 8f && math.abs(gp.angle.y - m_FollowPitch) < 6f;
            }
        }
        public void NudgeFollow(float3 center) { if (m_HasFollowTarget) { m_FollowPivot = math.lerp(m_FollowPivot, center, 0.35f); m_LastActivity = UnityEngine.Time.realtimeSinceStartup; } }
        /// <summary>Seconds without actions after which the camera is handed back to the player (unless Hold).</summary>
        public float IdleReleaseSeconds = 20f;
        public void SetIdleDrift(float degPerSec) { m_IdleYawDrift = degPerSec; }

        public void Play(Shot s)
        {
            if (!Cinematic) { Mod.Log.Info("shot skipped: cinematic shots are off"); return; }
            if (!Core.Player.HideUIInShots) s.HideUI = false;
            m_Shots.Enqueue(s); if (CurrentMode != Mode.Shot) Enter(Mode.Shot); }
        public void StopShots() { m_Shots.Clear(); m_Shot = null; if (CurrentMode == Mode.Shot) Enter(m_HasFollowTarget ? Mode.Follow : Mode.Off); }
        public void Release() { m_Shots.Clear(); m_Shot = null; m_HasFollowTarget = false; Hold = false; Enter(Mode.Off); }

        void SyncFromCamera()
        {
            var gp = m_Cam?.gamePlayController;
            if (gp == null) return;
            m_FollowPivot = gp.pivot; m_FollowZoom = gp.zoom; m_FollowYaw = gp.angle.x; m_FollowPitch = gp.angle.y;
        }

        void Enter(Mode m)
        {
            if (m_Cam == null) return;
            var prev = CurrentMode;
            CurrentMode = m;
            if (m == Mode.Shot && prev != Mode.Shot)
            {
                var cine = m_Cam.cinematicCameraController;
                if (cine != null)
                {
                    cine.TryMatchPosition(m_Cam.activeCameraController);
                    m_Cam.activeCameraController = cine;
                    cine.inputEnabled = false; cine.collisionsEnabled = false;
                }
            }
            if (m != Mode.Shot && prev == Mode.Shot)
            {
                var gp = m_Cam.gamePlayController;
                if (gp != null && m_Cam.cinematicCameraController != null)
                {
                    gp.TryMatchPosition(m_Cam.cinematicCameraController);
                    m_Cam.activeCameraController = gp;
                    m_Cam.cinematicCameraController.inputEnabled = true;
                    SyncFromCamera();
                }
                SetUIHidden(false);
            }
            BlockPlayerCamera(m != Mode.Off);
        }

        void BlockPlayerCamera(bool block)
        {
            try
            {
                if (block && m_CameraBarrier == null) m_CameraBarrier = InputManager.instance.CreateMapBarrier("Camera", "ClaudeCity.Director");
                if (m_CameraBarrier != null) m_CameraBarrier.blocked = block;
            }
            catch (Exception e) { Mod.Log.Warn("camera barrier: " + e.Message); }
        }

        public void SetUIHidden(bool hidden)
        {
            if (m_UIHidden == hidden) return;
            try { var ui = GameManager.instance?.userInterface; if (ui?.view != null) ui.view.enabled = !hidden; m_UIHidden = hidden; }
            catch (Exception e) { Mod.Log.Warn("hide ui: " + e.Message); }
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (!G.CityLoaded || m_Cam == null) return;
            float dt = math.min(UnityEngine.Time.unscaledDeltaTime, 0.1f);
            switch (CurrentMode)
            {
                case Mode.Follow:
                    UpdateFollow(dt);
                    if (!Hold && m_IdleYawDrift == 0 && !(Core.ApiSystem.Instance?.ActionRunning ?? false) && UnityEngine.Time.realtimeSinceStartup - m_LastActivity > IdleReleaseSeconds) Release();
                    break;
                case Mode.Shot: UpdateShot(); break;
            }
        }

        void UpdateFollow(float dt)
        {
            var gp = m_Cam.gamePlayController;
            if (gp == null || !m_HasFollowTarget) return;
            if (!ReferenceEquals(m_Cam.activeCameraController, gp)) return;   // something else (photo mode, follow car) owns the camera
            m_FollowYaw += m_IdleYawDrift * dt;
            float k = 1f - math.exp(-FollowSharpness * dt);
            float3 pivot = math.lerp((float3)gp.pivot, m_FollowPivot, k);
            float zoom = math.lerp(gp.zoom, m_FollowZoom, k);
            float2 ang = gp.angle;
            float yaw = ang.x + DeltaAngle(ang.x, m_FollowYaw) * k;
            float pitch = math.lerp(ang.y, m_FollowPitch, k);
            gp.pivot = pivot; gp.zoom = zoom; gp.angle = new float2(yaw, pitch);
        }

        void UpdateShot()
        {
            var cine = m_Cam.cinematicCameraController;
            if (cine == null) { StopShots(); return; }
            if (m_Shot == null)
            {
                if (m_Shots.Count == 0) { Enter(m_HasFollowTarget ? Mode.Follow : Mode.Off); return; }
                m_Shot = m_Shots.Dequeue(); m_ShotStart = UnityEngine.Time.realtimeSinceStartup;
                SetUIHidden(m_Shot.HideUI);
            }
            float t = (UnityEngine.Time.realtimeSinceStartup - m_ShotStart) / math.max(0.1f, m_Shot.Duration);
            m_Shot.Eval(m_Shot.Ease(t), out var pos, out var pitch, out var yaw);
            cine.inputEnabled = false;
            cine.position = pos;
            cine.rotation = new Vector3(pitch, yaw, 0);
            if (m_Shot.Fov > 0) cine.fov = m_Shot.Fov;
            cine.SnapToTarget();
            if (t >= 1f) m_Shot = null;
        }

        public static float DeltaAngle(float a, float b) { float d = (b - a) % 360f; if (d > 180) d -= 360; if (d < -180) d += 360; return d; }
        public static void LookAngles(float3 from, float3 to, out float pitch, out float yaw)
        {
            float3 d = math.normalizesafe(to - from, new float3(0, 0, 1));
            yaw = math.degrees(math.atan2(d.x, d.z));
            pitch = -math.degrees(math.asin(math.clamp(d.y, -1, 1)));
        }

        public object Describe()
        {
            var a = m_Cam?.activeCameraController;
            return new
            {
                mode = CurrentMode.ToString(), shot = ShotKind, queuedShots = m_Shots.Count, autoFollow = AutoFollow, cinematic = Cinematic,
                controller = a?.GetType().Name, position = a != null ? (float3)a.position : default, pivot = a != null ? (float3)a.pivot : default,
                rotation = a != null ? new float2(a.rotation.x, a.rotation.y) : default, zoom = a?.zoom, uiHidden = m_UIHidden,
            };
        }
    }
}
