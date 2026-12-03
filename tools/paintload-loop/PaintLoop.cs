// Test-only driver for the paint-load crash loop (see run-loop.sh).
// With PAINTLOOP_DIR set it starts single player Navezgane / PaintLoop
// from the main menu, spawns, turns on god and fly mode, flies to a
// row of points across the map for about a minute (so many chunks and
// pooled block models get built), checks that paint textures can be
// read back from their bundles, writes done.txt and quits.
// Without PAINTLOOP_DIR it does nothing.
using System;
using System.Collections;
using System.IO;
using UnityEngine;

namespace PaintLoadLoop
{
    public class PaintLoopMod : IModApi
    {
        public void InitMod(Mod _modInstance)
        {
            string dir = Environment.GetEnvironmentVariable("PAINTLOOP_DIR");
            if (string.IsNullOrEmpty(dir) || GameManager.IsDedicatedServer) return;
            Directory.CreateDirectory(dir);
            ModEvents.MainMenuOpened.RegisterHandler(OnMenu);
            var go = new GameObject("PaintLoadLoop");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Loop>().Dir = dir;
            Log.Out("[PaintLoop] armed: " + dir);
        }

        private static void OnMenu(ref ModEvents.SMainMenuOpenedData _data) { Loop.MenuOpen = true; }
    }

    public class Loop : MonoBehaviour
    {
        public static bool MenuOpen;
        public string Dir;
        private float started;
        private bool done;

        private static readonly Vector2[] Points = {
            new Vector2(0, 0), new Vector2(700, 700), new Vector2(-700, 700),
            new Vector2(-700, -700), new Vector2(700, -700), new Vector2(1400, 0),
            new Vector2(-1400, 0), new Vector2(0, 1400), new Vector2(0, -1400),
        };

        private void Start() { started = Time.realtimeSinceStartup; StartCoroutine(Run()); }

        private void Update()
        {
            if (done || Time.realtimeSinceStartup - started < 900f) return;
            Say("GAVE UP: 15 minutes passed");
            Finish("timeout");
        }

        private void Say(string line) { Log.Out("[PaintLoop] " + line); }

        private void Finish(string how)
        {
            if (done) return;
            done = true;
            StopAllCoroutines();
            try { File.WriteAllText(Path.Combine(Dir, "done.txt"), how); } catch { }
            Application.Quit();
        }

        private static bool MenuReady()
        {
            if (MenuOpen) return true;
            var ui = LocalPlayerUI.primaryUI;
            return ui != null && XUiC_MainMenu.ID != "" && ui.windowManager.IsWindowOpen(XUiC_MainMenu.ID);
        }

        private IEnumerator Run()
        {
            while (!MenuReady()) yield return null;
            yield return new WaitForSecondsRealtime(3f);
            GamePrefs.Set(EnumGamePrefs.GameWorld, "Navezgane");
            GamePrefs.Set(EnumGamePrefs.GameName, "PaintLoop");
            var where = PathAbstractions.WorldsSearchPaths.GetLocation("Navezgane");
            GamePrefs.Set(EnumGamePrefs.GameWorldLocationType, (int)where.Type);
            GamePrefs.Set(EnumGamePrefs.GameMode, "GameModeSurvival");
            var err = SingletonMonoBehaviour<ConnectionManager>.Instance.StartServers("", true);
            Say("starting Navezgane / PaintLoop: " + err);
            if (err != NetworkConnectionError.NoError) { Finish("could not start"); yield break; }

            World world; EntityPlayerLocal me;
            while (true)
            {
                var ui = LocalPlayerUI.primaryUI;
                if (ui != null && XUiC_SpawnSelectionWindow.ID != "" && ui.windowManager.IsWindowOpen(XUiC_SpawnSelectionWindow.ID))
                {
                    GameManager.Instance.canSpawnPlayer = true;
                    ui.windowManager.Close(XUiC_SpawnSelectionWindow.ID);
                }
                world = GameManager.Instance.World;
                me = world != null ? world.GetPrimaryPlayer() : null;
                if (me != null && me.Spawned) break;
                yield return null;
            }
            Say("spawned at " + me.position.ToString("F1"));
            yield return new WaitForSecondsRealtime(5f);
            me.IsGodMode.Value = true;
            me.IsFlyMode.Value = true;
            me.Buffs.AddBuff("god");

            foreach (var p in Points)
            {
                me.TeleportToPosition(new Vector3(p.x, 120f, p.y));
                Say("flew to " + p);
                yield return new WaitForSecondsRealtime(7f);
            }

            // Read the paint textures back from every Washitsu atlas bundle
            int bundles = 0, read = 0;
            foreach (var kv in AssetBundleManager.Instance.dictAssetBundleRefs)
            {
                if (kv.Key.IndexOf("Atlas_", StringComparison.OrdinalIgnoreCase) < 0) continue;
                bundles++;
                var ab = kv.Value.assetBundle;
                if (ab == null) continue;
                foreach (var name in ab.GetAllAssetNames())
                {
                    if (!name.EndsWith("_diffuse.png")) continue;
                    var tex = ab.LoadAsset<Texture>(name);
                    if (tex == null) continue;
                    read++;
                    if (read == 1) Say("paint texture " + name + " " + tex.width + "x" + tex.height);
                }
            }
            Say("atlas bundles " + bundles + ", diffuse textures read " + read);
            Finish("ok");
        }
    }
}
