#if TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using HarmonyLib;
using ICSCoop;
using Steamworks;
using UnityEngine;

namespace CafeTogether
{
    // Drives the add-on by itself, plays two pretend friends, and saves screenshots. Only in "build.ps1 -Test".
    class SelfTest : MonoBehaviour
    {
        string _dir;
        readonly List<KeyValuePair<ulong, byte[]>> _out = new List<KeyValuePair<ulong, byte[]>>();
        static readonly CSteamID A = new CSteamID(76561202255233001UL), Bb = new CSteamID(76561202255233002UL);

        void Start() { _dir = Path.Combine(Paths.ConfigPath, "ct_test"); Directory.CreateDirectory(_dir); StartCoroutine(Run()); }
        void Say(string s) { CafeTogetherPlugin.Log.LogMessage("[TEST] " + s); }
        void Check(bool ok, string s) { Say((ok ? "OK " : "FAIL ") + s); }
        IEnumerator Shot(string n) { yield return new WaitForSecondsRealtime(0.7f); ScreenCapture.CaptureScreenshot(Path.Combine(_dir, n + ".png")); yield return new WaitForSecondsRealtime(0.5f); }
        IEnumerator Until(Func<bool> f, float max, string what)
        {
            float end = Time.realtimeSinceStartup + max;
            while (!f() && Time.realtimeSinceStartup < end) yield return null;
            Check(f(), what);
        }
        string State() { return "cafe=" + PlayerPrefs.GetString("cafename") + " money=" + PlayerPrefs.GetFloat("money") + " slot=" + Path.GetFileName(CoopSaves.Active ?? "") + " pending=" + SaveTransfer.RestorePending; }

        static byte[] Msg(byte kind, Action<BinaryWriter> body)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(kind); body(w); w.Flush(); return ms.ToArray();
        }
        static byte[] Claim(int i, string n) { return Msg(3, w => { w.Write(i); w.Write(n); }); }
        static byte[] Save(int i, int rev, string cafe, byte[] d) { return Msg(6, w => { w.Write(i); w.Write(rev); w.Write(cafe); w.Write(4321f); w.Write(7); w.Write(d.Length); w.Write(d); }); }
        byte[] Last(CSteamID to, byte kind) { return _out.Where(o => o.Key == to.m_SteamID && o.Value[0] == kind).Select(o => o.Value).LastOrDefault(); }

        void LookAt(int i)
        {
            var spots = (Vector3[])AccessTools.Field(typeof(Storefronts), "Spots").GetValue(null);
            var faces = (Vector3[])AccessTools.Field(typeof(Storefronts), "Faces").GetValue(null);
            _cam.transform.position = spots[i] + faces[i] * 4f + Vector3.up * 1.7f + Vector3.Cross(Vector3.up, faces[i]) * 0.8f;
            _cam.transform.LookAt(spots[i] + Vector3.up * 1.6f);
        }
        Camera _cam;

        IEnumerator Run()
        {
            var net = PlaceNet.I;
            yield return Until(() => Session.InMenu && FindObjectOfType<MenuManager>() != null && CoopManager.SteamReady, 60, "main menu and Steam");
            yield return new WaitForSecondsRealtime(1f);
            string before = State();
            Say("before: " + before);
            var real = net.Sender;
            net.Sender = (to, d, sure) => _out.Add(new KeyValuePair<ulong, byte[]>(to.m_SteamID, d));

            // ---- host a city with 3 places ----
            Session.I.Mode = PlayMode.Own;
            Session.I.OpenToFriends = false;
            Session.I.PlaceCount = 3;
            Screens.I.TestPage("Host");
            yield return Shot("menu_host");
            MainMenu.LobbyOpen = false;
            Session.I.AutoInvite = false;
            Session.I.StartCafe(null, "CT Test", true);
            yield return Until(() => CoopManager.InGame && Session.M.IsHost && Session.I.InGroup, 60, "city is open");
            string slot = CoopSaves.Active;
            Check(net.IsHost && net.Book.List.Count == 3 && SteamMatchmaking.GetLobbyMemberLimit(Session.I.Group) == 4, "3 places, room for 4 players");
            FindObjectOfType<GameTipsManager>().WelComeToGameTipsClose();

            // ---- two pretend friends ----
            var save = File.ReadAllBytes(slot);
            net.Handle(A, Claim(0, "Test Friend"));
            Check(net.Book.List[0].Owner == A.m_SteamID && Last(A, 4) != null, "friend A got place 1");
            net.Handle(Bb, Claim(0, "Other"));
            Check(net.Book.List[0].Owner == A.m_SteamID && Last(Bb, 5) != null && Last(Bb, 4) == null, "friend B can't take A's place");
            net.Handle(Bb, Save(0, 99, "Hacked", save));
            Check(net.Book.List[0].Rev == 0, "friend B can't write into A's place");
            net.Handle(A, Save(0, 3, "Pixel Palace", save));
            Check(net.Book.List[0].Rev == 3 && Last(A, 7) != null, "A's place is saved with the host");
            net.Handle(A, Save(0, 2, "Old", save));
            Check(net.Book.List[0].Cafe == "Pixel Palace", "an older save can't replace a newer one");
            net.Handle(A, Claim(2, "Test Friend"));
            Check(net.Book.List[2].Free, "A can't hold two places");
            var disk = PlaceBook.Open(slot);
            var data = disk.Read(0);
            Check(disk.Id == net.Book.Id && disk.List.Count == 3 && disk.List[0].Owner == A.m_SteamID && disk.List[0].Cafe == "Pixel Palace" && data != null && data.SequenceEqual(save), "it is all there after reopening the save");
            disk.Resize(1); Check(disk.List.Count == 1, "free places can be removed");
            _out.Clear();
            net.Handle(A, Claim(0, "Test Friend"));
            byte[] grant = Last(A, 4);
            Check(grant != null && grant.Length > save.Length, "A comes back and gets the saved place");

            // ---- storefronts ----
            yield return Until(() => GameObject.Find("CafeTogether_Place3") != null, 5, "3 storefronts stand in the city");
            _cam = new GameObject("testcam").AddComponent<Camera>();
            _cam.CopyFrom(Camera.main); _cam.depth = 50; _cam.targetTexture = null;
            for (int i = 0; i < 3; i++) { LookAt(i); yield return Shot("front" + (i + 1)); }
            var st = AvatarState.Capture().Value;
            st.Pos = new Vector3(66.4f, -3f, 120.6f); st.HeldSlot = -1; st.Yaw = 200;
            net.OnStreet(A, st.Write(new Writer((Msg)4)).Done());
            LookAt(0);
            yield return null;
            Check(net.Walkers == 1, "a friend shows up in the street");
            yield return Shot("street_friend");
            // Friend A online with an open cafe: lit shop, prompt at the door.
            Action online = () => { if (!Session.I.Members.Any(m => m.Id == A)) Session.I.Members.Add(new Member { Id = A, Name = "Test Friend", Cafe = "Pixel Palace", World = 1, State = "open" }); };
            for (float e = Time.realtimeSinceStartup + 0.6f; Time.realtimeSinceStartup < e;) { online(); yield return null; }
            ScreenCapture.CaptureScreenshot(Path.Combine(_dir, "front_open.png"));
            for (float e = Time.realtimeSinceStartup + 0.4f; Time.realtimeSinceStartup < e;) { online(); yield return null; }
            Destroy(_cam.gameObject);
            var body = Camera.main.GetComponentInParent<CharacterController>();
            var was = body.transform.position; var turn = body.transform.rotation;
            body.enabled = false;
            body.transform.position = new Vector3(66.6f, -2f, 120.7f); body.transform.rotation = Quaternion.LookRotation(Vector3.left);
            for (float e = Time.realtimeSinceStartup + 0.6f; Time.realtimeSinceStartup < e;) { online(); yield return null; }
            string hint = (string)AccessTools.Field(typeof(Storefronts), "_hint").GetValue(Storefronts.I);
            Check(hint == "E   Visit Test Friend", "prompt at the door: " + hint);
            ScreenCapture.CaptureScreenshot(Path.Combine(_dir, "door_prompt.png"));
            for (float e = Time.realtimeSinceStartup + 0.4f; Time.realtimeSinceStartup < e;) { online(); yield return null; }
            body.transform.position = was; body.transform.rotation = turn; body.enabled = true;
            Session.I.Members.RemoveAll(m => m.Id == A);
            Check(PlaceNet.InsideCafe(new Vector3(50, -2, 126)) && !PlaceNet.InsideCafe(new Vector3(65.5f, -2, 121.6f)) && !PlaceNet.InsideCafe(new Vector3(54, -2, 112)), "inside and outside the cafe are told apart");
            Screens.I.OpenPanel();
            yield return Shot("panel_city");
            Screens.I.ClosePanel(true);
            FindObjectOfType<GameTipsManager>().YesMenuButton();
            yield return Until(() => Session.InMenu && !Session.M.Online && !Session.I.InGroup, 30, "host back at the menu");
            yield return new WaitForSecondsRealtime(1.6f);

            // ---- now this PC is the guest, a pretend host answers ----
            Session.I.Group = new CSteamID(109775240000000001UL);
            Session.I.HostId = A;
            Session.I.Mode = PlayMode.Own;
            string id = Guid.NewGuid().ToString("N");
            ulong me = SteamUser.GetSteamID().m_SteamID;
            Action<int> list = rev => net.Handle(A, Msg(2, w =>
            {
                w.Write(id); w.Write(3);
                w.Write(rev > 0 ? me : 0UL); w.Write(rev > 0 ? "Me" : ""); w.Write(rev > 0 ? "My Corner" : ""); w.Write(rev > 0 ? 20000f : 0f); w.Write(rev > 0 ? 1 : 0); w.Write(rev);
                w.Write(Bb.m_SteamID); w.Write("Other"); w.Write("Lag Lounge"); w.Write(900f); w.Write(4); w.Write(5);
                w.Write(0UL); w.Write(""); w.Write(""); w.Write(0f); w.Write(0); w.Write(0);
            }));
            list(0);
            Screens.I.TestPage("Places");
            yield return Shot("menu_places");
            net.Handle(Bb, Msg(5, w => w.Write("fake")));
            Check(net.Problem == "", "only the host is listened to");
            _out.Clear();
            net.Claim(0, "My Corner", true);
            net.Handle(A, Msg(4, w => { w.Write(0); w.Write(0); w.Write(0); }));
            string mine = net.MyFile;
            yield return Until(() => CoopManager.InGame && Session.M.IsHost, 60, "guest starts in the new place");
            Check(CoopSaves.Active == mine && PlayerPrefs.GetString("cafename") == "My Corner", "guest plays in the place's own save");
            FindObjectOfType<GameTipsManager>().WelComeToGameTipsClose();
            yield return new WaitForSecondsRealtime(4.5f);
            _out.Clear();
            AccessTools.PropertySetter(typeof(CoopManager), "Money").Invoke(null, new object[] { 12345f });
            FindObjectOfType<GameTipsManager>().YesMenuButton();
            var up = Last(A, 6);
            Check(up != null, "leaving sends the place to the host");
            yield return Until(() => Session.InMenu && !Session.M.Online, 30, "guest back at the menu");
            yield return new WaitForSecondsRealtime(1.6f);
            Check(State() == before, "guest's own save untouched: " + State());
            if (up != null)
            {
                var r = new BinaryReader(new MemoryStream(up), Encoding.UTF8);
                r.ReadByte(); r.ReadInt32(); int rev = r.ReadInt32(); string cafe = r.ReadString(); float money = r.ReadSingle(); r.ReadInt32(); var d = r.ReadBytes(r.ReadInt32());
                Check(cafe == "My Corner" && Mathf.Abs(money - 12345f) < 1f, "the host gets the right name and money: " + cafe + " " + money);

                // Come back on "another PC": no local copy, everything comes from the host.
                File.Delete(mine); File.Delete(Path.ChangeExtension(mine, ".rev"));
                Session.I.Group = new CSteamID(109775240000000001UL); Session.I.HostId = A; Session.I.Mode = PlayMode.Own;
                list(rev);
                net.Claim(0, "", false);
                net.Handle(A, Msg(4, w => { w.Write(0); w.Write(rev); w.Write(d.Length); w.Write(d); }));
                yield return Until(() => CoopManager.InGame && Session.M.IsHost, 60, "guest comes back to the same place");
                float now = (float)AccessTools.PropertyGetter(typeof(CoopManager), "Money").Invoke(null, null);
                Check(PlayerPrefs.GetString("cafename") == "My Corner" && Mathf.Abs(now - 12345f) < 1f, "same cafe, same money: " + now);
                FindObjectOfType<GameTipsManager>().YesMenuButton();
                yield return Until(() => Session.InMenu && !Session.M.Online, 30, "back at the menu again");
                yield return new WaitForSecondsRealtime(1f);
            }
            Check(State() == before, "own save untouched at the end: " + State());
            File.Delete(mine); File.Delete(Path.ChangeExtension(mine, ".rev"));
            CoopSaves.Delete(slot);
            string pd = Path.Combine(Path.Combine(Paths.ConfigPath, "CafeTogether"), Path.GetFileNameWithoutExtension(slot));
            if (Directory.Exists(pd)) Directory.Delete(pd, true);
            net.Sender = real;
            Say("DONE");
            yield return new WaitForSecondsRealtime(0.5f);
            Application.Quit();
        }
    }
}
#endif
