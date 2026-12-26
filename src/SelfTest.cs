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

        Camera _cam;

        void Eye(float x, float y, float z, float tx, float ty, float tz) { _cam.transform.position = new Vector3(x, y, z); _cam.transform.LookAt(new Vector3(tx, ty, tz)); }
        IEnumerator CafeStreetPart()
        {
            var net = PlaceNet.I;
            float t0 = Time.realtimeSinceStartup;
            yield return Until(() => CafeStreet.I.Ready, 15, "Cafe Street with " + net.Places.Count + " cafes is built");
            var cafes = CafeStreet.I.Cafes;
            Say("built in " + (Time.realtimeSinceStartup - t0).ToString("F1") + "s, things of mine " + Look.Capture().Items.Count + ", look bytes " + Look.Capture().Pack().Length + ", renderers " + cafes[0].Top.GetComponentsInChildren<Renderer>(true).Length);
            Say("walls turned " + string.Join(" ", GameObject.Find("InGameModels/InternetCafe/Building/Walls").transform.Cast<Transform>().GroupBy(w => (w.eulerAngles.y % 90f).ToString("F1")).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Key + "x" + g.Count()).ToArray()));

            // Friend A's cafe, furnished and open.
            var look = Look.Capture(); look.Name = "Pixel Palace"; look.Open = true; look.Rooms = 0x43; look.Wall = "WoodSiding2"; look.Trash = new byte[look.Trash.Length];
            Action<string, float, float, float, float> put = (id, x, y, z, yaw) => look.Items.Add(new Look.Item { Id = id, Pos = Look.Door + Quaternion.Inverse(Look.Turn) * new Vector3(x, y, z), Rot = Quaternion.Inverse(Look.Turn) * Quaternion.Euler(0, yaw, 0) });
            int mine = look.Items.Count;
            for (int k = 0; k < 3; k++)
            {
                float z = -12.5f - k * 2.4f;
                put("table1", 3.2f, 0f, z, 0); put("chair2", 2.2f, 0f, z, 90); put("screen1", 3.3f, 0.95f, z, 0); put("case1", 3.3f, 0.95f, z + 0.6f, 0); put("keyboard1", 2.9f, 0.92f, z, 0);
            }
            put("arcade1", -3.4f, 0, -13f, 90); put("poster", 4.6f, 1.6f, -10f, 90);
            var packed = look.Pack();
            net.Handle(A, Msg(9, w => { w.Write(A.m_SteamID); w.Write(packed); }));
            Check(net.Looks.ContainsKey(A.m_SteamID) && net.Book.ReadLook(0) != null, "A's cafe look arrived and is kept in the save, bytes " + packed.Length);
            net.Handle(new CSteamID(5), Msg(9, w => { w.Write(A.m_SteamID); w.Write(packed); }));
            Check(!net.Looks.ContainsKey(5), "a stranger can't send a cafe");
            net.Handle(A, Msg(9, w => { w.Write(A.m_SteamID); w.Write(new byte[] { 1, 2, 3, 4, 5 }); }));
            Check(net.Looks[A.m_SteamID].Name == "Pixel Palace", "broken data changes nothing");
            Action online = () => { if (!Session.I.Members.Any(m => m.Id == A)) Session.I.Members.Add(new Member { Id = A, Name = "Test Friend", Cafe = "Pixel Palace", World = 1, State = "open" }); };
            Func<float, IEnumerator> wait = s => Hold(online, s);
            yield return wait(1f);
            Check(cafes[0].Shows == A.m_SteamID && cafes[0].Unlocked && cafes[0].ThingCount == look.Items.Count && look.Items.Count >= mine + 5, "A's things stand in the copy: " + cafes[0].ThingCount + " of " + look.Items.Count);

            // Customers and A inside, as they'd arrive from A's own game.
            var spots = new[] { new Vector3(-0.5f, 0, -6f), new Vector3(1.5f, 0, -10f), new Vector3(0.5f, 0, -13f) };
            var civ = FindObjectsOfType<Civil>()[0]; int hash = civ.anim.GetCurrentAnimatorStateInfo(0).fullPathHash;
            Action crowd = () =>
            {
                online();
                net.Handle(A, Msg(12 , w => { for (int k = 0; k < 3; k++) { var p = Look.Door + Quaternion.Inverse(Look.Turn) * spots[k]; w.Write((byte)k); w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(k * 100f); w.Write(hash); w.Write(0.2f); w.Write(0); } }));
                var st = AvatarState.Capture().Value; st.Pos = Look.Door + Quaternion.Inverse(Look.Turn) * new Vector3(1f, 0, -3f); st.HeldSlot = -1; st.Yaw = 164.6f;
                var inner = st.Write(new Writer((Msg)4)).Done();
                net.Handle(A, Msg(10, w => { w.Write(A.m_SteamID); w.Write(inner); }));
            };
            var real = Camera.main.GetComponentInParent<CharacterController>(); var home = real.transform.position;
            real.enabled = false; real.transform.position = new Vector3(50f, 0.2f, 46f); real.enabled = true;
            yield return Hold(crowd, 1f);
            Check(cafes[0].PeopleCount == 3 && net.Walkers == 1, "customers and A are in the copy: " + cafes[0].PeopleCount);
            var ap = net.WalkerSpots().First(); Check((ap - (Street.Doors[0] + new Vector3(1f, 0, -3f))).magnitude < 0.7f, "A stands behind the right door: " + ap);

            _cam = new GameObject("testcam").AddComponent<Camera>();
            _cam.CopyFrom(Camera.main); _cam.depth = 50; _cam.targetTexture = null;
            Eye(71f, 1.7f, 51.5f, 64f, 2.2f, 51.5f); yield return Snap("s1_passage", crowd);
            Eye(63f, 1.7f, 48f, 40f, 1.8f, 45f); yield return Snap("s2_street", crowd);
            Eye(0f, 1.7f, 48f, 30f, 1.8f, 46f); yield return Snap("s3_street_back", crowd);
            Eye(56.5f, 1.7f, 49f, 56.3f, 1.7f, 42f); yield return Snap("s4_front", crowd);
            Eye(56.5f, 1.6f, 41f, 56f, 1.3f, 30f); yield return Snap("s5_inside", crowd);
            Eye(56f, 1.6f, 26f, 56f, 1.2f, 42f); yield return Snap("s6_inside_back", crowd);
            Eye(34f, 1.7f, 48f, 34f, 1.7f, 42f); yield return Snap("s7_away", crowd);
            Eye(12f, 1.7f, 48f, 12f, 1.7f, 42f); yield return Snap("s8_free", crowd);
            for (int k = 0; k < 4; k++) { var a = Quaternion.Euler(0, k * 90f + 20f, 0) * Vector3.forward; Eye(56f, 1.6f, 28f, 56f + a.x, 1.35f, 28f + a.z); yield return Snap("r" + k + "_room", crowd); }
            Eye(66.5f, 1.7f, 53f, 60f, 1.7f, 46f); yield return Snap("s0_through", crowd);
            Eye(40f, 40f, 75f, 36f, 0f, 40f); yield return Snap("s9_above", crowd);
            Destroy(_cam.gameObject);
            var at = new[] { new Vector3(70f, 0.2f, 51.5f), new Vector3(58f, 0.2f, 49f), new Vector3(50f, 0.2f, 46f), new Vector3(-2f, 0.2f, 48f), new Vector3(56f, 0.2f, 36f) };
            var to = new[] { 270f, 80f, 270f, 90f, 180f };
            for (int k = 0; k < at.Length; k++)
            {
                real.enabled = false; real.transform.position = at[k]; real.transform.rotation = Quaternion.Euler(0, to[k], 0); real.enabled = true;
                yield return Hold(crowd, 0.5f);
                int f0 = Time.frameCount; float s0 = Time.realtimeSinceStartup; yield return Hold(crowd, 0.8f);
                Say("fps at " + at[k] + " " + ((Time.frameCount - f0) / (Time.realtimeSinceStartup - s0)).ToString("F0"));
                ScreenCapture.CaptureScreenshot(Path.Combine(_dir, "a" + k + "_eyes.png")); yield return null; yield return null;
            }

            // Walk there for real: from the dead end through the passage, along the street and into A's cafe.
            var body = Camera.main.GetComponentInParent<CharacterController>();
            var was = home; var turn = body.transform.rotation;
            body.enabled = false; body.transform.position = new Vector3(70f, 0.3f, 51.5f); body.enabled = true;
            foreach (var goal in new[] { new Vector3(62f, 0, 51.5f), new Vector3(57f, 0, 46f), new Vector3(55.4f, 0, 43.4f), new Vector3(55.4f, 0, 38.5f) })
            {
                float end = Time.realtimeSinceStartup + 5f; Vector3 d;
                while ((d = goal - body.transform.position).sqrMagnitude > 0 && new Vector2(d.x, d.z).magnitude > 0.35f && Time.realtimeSinceStartup < end) { online(); d.y = 0; body.Move(d.normalized * 4f * Time.deltaTime + Vector3.down * 0.05f); yield return null; }
                d.y = 0; Check(d.magnitude < 0.6f && Mathf.Abs(body.transform.position.y - 0f) < 1.5f, "walked to " + goal + ", now at " + body.transform.position);
                yield return Hold(online, 0.5f);
            }
            Check(CafeStreet.I.Around(body.transform.position + Vector3.up * 0.2f) == cafes[0], "I am inside A's cafe");
            var sent = net.WalkMsg(); ulong zone = BitConverter.ToUInt64(sent, 1); var me = AvatarState.Read(new Reader(sent.Skip(9).ToArray()));
            Check(zone == A.m_SteamID && Look.Inside(me.Pos), "in A's own game I'm in the real cafe at " + me.Pos);
            var desk = cafes[0].Out(CafeStreet.DeskAt);
            body.enabled = false; body.transform.position = new Vector3(desk.x - 1f, 0.2f, desk.z + 0.4f); body.enabled = true;
            yield return Hold(online, 0.6f);
            Check(CafeStreet.I.Hint == "E   Work here with Test Friend", "offer at the desk: " + CafeStreet.I.Hint + " eye " + (Camera.main.transform.position - desk));
            body.enabled = false; body.transform.position = Street.Doors[2] + new Vector3(0.6f, 0.2f, 1.5f); body.enabled = true;
            yield return Hold(online, 0.6f);
            Check(CafeStreet.I.Hint.StartsWith("This cafe is free") && !cafes[2].DoorOpen, "free cafe stays shut: " + CafeStreet.I.Hint);
            CafeStreet.I.Clear(); CafeStreet.I.Rescue();
            Check((body.transform.position - new Vector3(70f, 0.3f, 51.5f)).magnitude < 0.5f, "when the street goes away I'm put back in the city");
            yield return Until(() => CafeStreet.I.Ready, 10, "the street is built again");
            Say("doors " + string.Join(" ", CafeStreet.I.Cafes.Select(c => c.Shows.ToString()).ToArray()));
            body.enabled = false; body.transform.position = was; body.transform.rotation = turn; body.enabled = true;
            Session.I.Members.RemoveAll(m => m.Id == A);
            Check(PlaceNet.InsideCafe(new Vector3(50, -2, 126)) && PlaceNet.InsideCafe(new Vector3(44, 0.2f, 155)) && !PlaceNet.InsideCafe(new Vector3(65.5f, -2, 121.6f)) && !PlaceNet.InsideCafe(new Vector3(54, -2, 112)), "inside and outside the cafe are told apart");
            var ents = SaveTransfer.Deserialize(File.ReadAllBytes(CoopSaves.Active));
            Action<string, int, float, string, SaveTransfer.Kind> ent = (k, n, f, s, ty) => ents.Add(new SaveTransfer.Entry { Key = k, Type = ty, I = n, F = f, S = s });
            ent("zz9bool", 20, 0, null, SaveTransfer.Kind.Int); ent("zz9itemid", 0, 0, "chair2", SaveTransfer.Kind.String);
            ent("zz9posX", 0, 50f, null, SaveTransfer.Kind.Float); ent("zz9posY", 0, -3f, null, SaveTransfer.Kind.Float); ent("zz9posZ", 0, 126f, null, SaveTransfer.Kind.Float); ent("zz9rotY", 0, 90f, null, SaveTransfer.Kind.Float);
            ent("buysecondlock", 50, 0, null, SaveTransfer.Kind.Int);
            var old = Look.FromSave(SaveTransfer.Serialize(ents));
            Check(old.Name == "CT Test" && old.Items.Any(q => q.Id == "chair2" && (q.Pos - new Vector3(50f, -3f, 126f)).magnitude < 0.01f) && (old.Rooms & 2) != 0, "furniture and rooms are read from an older save: " + old.Items.Count);
            var again = Look.Unpack(old.Pack());
            Check(again != null && again.Items.Count == old.Items.Count && again.Rooms == old.Rooms, "it survives being sent");
            int fr = Time.frameCount; float ft = Time.realtimeSinceStartup; yield return new WaitForSecondsRealtime(1f);
            Say("frames per second at home " + ((Time.frameCount - fr) / (Time.realtimeSinceStartup - ft)).ToString("F0"));
        }
        IEnumerator Hold(Action each, float s) { for (float e = Time.realtimeSinceStartup + s; Time.realtimeSinceStartup < e;) { each(); yield return null; } }
        IEnumerator Snap(string n, Action each)
        {
            _cam.useOcclusionCulling = !CafeStreet.ThroughPassage(_cam.transform.position);
            yield return Hold(each, 0.5f);
            int fr = Time.frameCount; float ft = Time.realtimeSinceStartup;
            yield return Hold(each, 0.3f);
            Say(n + " fps " + ((Time.frameCount - fr) / (Time.realtimeSinceStartup - ft)).ToString("F0"));
            ScreenCapture.CaptureScreenshot(Path.Combine(_dir, n + ".png"));
            yield return Hold(each, 0.3f);
        }

        IEnumerator Run()
        {
            var net = PlaceNet.I;
            bool quick = File.Exists(Path.Combine(_dir, "short.txt"));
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

            yield return CafeStreetPart();
            Screens.I.OpenPanel();
            yield return Shot("panel_city");
            Screens.I.ClosePanel(true);
            FindObjectOfType<GameTipsManager>().YesMenuButton();
            yield return Until(() => Session.InMenu && !Session.M.Online && !Session.I.InGroup, 30, "host back at the menu");
            yield return new WaitForSecondsRealtime(1.6f);

            if (quick) { CoopSaves.Delete(slot); string qd = Path.Combine(Path.Combine(Paths.ConfigPath, "CafeTogether"), Path.GetFileNameWithoutExtension(slot)); if (Directory.Exists(qd)) Directory.Delete(qd, true); Say("DONE"); yield return new WaitForSecondsRealtime(0.5f); Application.Quit(); yield break; }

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
