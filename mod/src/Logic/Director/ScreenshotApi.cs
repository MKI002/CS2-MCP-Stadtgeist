using System;
using System.Collections;
using System.IO;
using System.Text.RegularExpressions;
using ClaudeCity.Core;
using UnityEngine;

namespace ClaudeCity.Director
{
    /// <summary>Lets a client look at the game: the frame as the player sees it, as a full-size PNG plus a small JPG preview.</summary>
    public sealed class ScreenshotApi
    {
        [Api("POST /camera/screenshot", "Save what the game shows right now (game UI included; hide it first with POST /ui/hide or use a camera_shot with hideUI) as a PNG in Mods/ClaudeCity/screenshots, plus a JPG preview. Returns both paths.",
            Args = "name (file name, default a timestamp); previewWidth (px, default 1280, 0 = no preview); quality (JPG 1-100, default 80)")]
        IEnumerator Shot(ApiRequest r, JobContext ctx)
        {
            var dir = Path.Combine(LogicLoader.Dir, "screenshots");
            Directory.CreateDirectory(dir);
            var name = Regex.Replace(r.Str("name") ?? DateTime.Now.ToString("yyyyMMdd-HHmmss"), "[^A-Za-z0-9_-]", "_");
            string png = Path.Combine(dir, name + ".png"), jpg = Path.Combine(dir, name + ".jpg");
            if (File.Exists(png)) File.Delete(png);
            ScreenCapture.CaptureScreenshot(png);   // Unity writes it after this frame has rendered
            var wait = new ClaudeCity.Core.WaitUntil(() => Ready(png), 15);
            yield return wait;
            if (wait.TimedOut) throw new ApiException(504, "the game wrote no screenshot (is the window minimized?)");

            int w = (int)r.Float("previewWidth", 1280);
            if (w <= 0) { yield return new { ok = true, png }; yield break; }
            var src = new Texture2D(2, 2);
            src.LoadImage(File.ReadAllBytes(png));
            int h = Mathf.Max(1, src.height * w / src.width);
            var rt = RenderTexture.GetTemporary(w, h, 0);
            Graphics.Blit(src, rt);
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var small = new Texture2D(w, h, TextureFormat.RGB24, false);
            small.ReadPixels(new Rect(0, 0, w, h), 0, 0); small.Apply();
            RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
            File.WriteAllBytes(jpg, small.EncodeToJPG(Mathf.Clamp((int)r.Float("quality", 80), 1, 100)));
            int sw = src.width, sh = src.height;
            UnityEngine.Object.Destroy(src); UnityEngine.Object.Destroy(small);
            yield return new { ok = true, png, jpg, width = sw, height = sh };
        }

        // the PNG exists and is no longer growing
        static bool Ready(string path)
        {
            try { using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) return new FileInfo(path).Length > 0; }
            catch { return false; }
        }
    }
}
