using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using ICSCoop;
using Steamworks;
using UnityEngine;

namespace CafeTogether
{
    // One friend's place inside the host's save.
    public class Place
    {
        public ulong Owner;
        public string OwnerName = "", Cafe = "";
        public float Money;
        public int Day, Rev;
        public bool Free { get { return Owner == 0; } }
    }

    // The places that belong to one of the host's saves, kept on the host's disk:
    //   BepInEx/config/CafeTogether/<save name>/places.txt and place1.bin ... place3.bin
    public class PlaceBook
    {
        public const int Max = 3;
        public string Id;
        public List<Place> List = new List<Place>();
        string _dir;

        static string DirOf(string slot)
        {
            return Path.Combine(Path.Combine(Paths.ConfigPath, "CafeTogether"), string.IsNullOrEmpty(slot) ? "solo" : Path.GetFileNameWithoutExtension(slot));
        }

        public static bool Exists(string slot) { return File.Exists(Path.Combine(DirOf(slot), "places.txt")); }

        public static PlaceBook Open(string slot)
        {
            var b = new PlaceBook { _dir = DirOf(slot), Id = Guid.NewGuid().ToString("N") };
            string f = Path.Combine(b._dir, "places.txt");
            if (!File.Exists(f) && File.Exists(f + ".tmp")) f += ".tmp";
            if (!File.Exists(f)) return b;
            var lines = File.ReadAllLines(f, Encoding.UTF8);
            b.Id = lines[0].Trim();
            foreach (var l in lines.Skip(1))
            {
                var c = l.Split('\t');
                if (c.Length < 6 || b.List.Count >= Max) continue;
                var p = new Place { OwnerName = c[1], Cafe = c[2] };
                ulong.TryParse(c[0], out p.Owner);
                float.TryParse(c[3], NumberStyles.Float, CultureInfo.InvariantCulture, out p.Money);
                int.TryParse(c[4], out p.Day);
                int.TryParse(c[5], out p.Rev);
                b.List.Add(p);
            }
            return b;
        }

        // Places can be added later. Taken places are never dropped.
        public int Least { get { int i = List.FindLastIndex(p => !p.Free); return Mathf.Max(1, i + 1); } }

        public void Resize(int n)
        {
            n = Mathf.Clamp(n, Least, Max);
            while (List.Count > n) List.RemoveAt(List.Count - 1);
            while (List.Count < n) List.Add(new Place());
        }

        static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' '); }

        public void Save()
        {
            Directory.CreateDirectory(_dir);
            var s = new StringBuilder().AppendLine(Id);
            foreach (var p in List)
                s.AppendLine(string.Join("\t", new[] { p.Owner.ToString(), Clean(p.OwnerName), Clean(p.Cafe), p.Money.ToString(CultureInfo.InvariantCulture), p.Day.ToString(), p.Rev.ToString() }));
            Replace(Path.Combine(_dir, "places.txt"), Encoding.UTF8.GetBytes(s.ToString()));
        }

        string DataFile(int i) { return Path.Combine(_dir, "place" + (i + 1) + ".bin"); }
        public byte[] Read(int i) { return File.Exists(DataFile(i)) ? File.ReadAllBytes(DataFile(i)) : null; }
        public void Write(int i, byte[] data) { Directory.CreateDirectory(_dir); Replace(DataFile(i), data); }

        public static void Replace(string file, byte[] data)
        {
            File.WriteAllBytes(file + ".tmp", data);
            if (File.Exists(file)) File.Delete(file);
            File.Move(file + ".tmp", file);
        }
    }

    // Talks to the other players in the group: claiming places, storing them in the host's save,
    // and where everyone is in the streets.
    public class PlaceNet : MonoBehaviour
    {
        public static PlaceNet I;
        const int Channel = 9;
        const int MaxSave = 900 * 1024;
        enum Kind : byte { Hello = 1, List, Claim, Grant, Deny, Save, Saved, Street }

        // Host side
        public PlaceBook Book;
        // Everyone: the places as last heard from the host
        public List<Place> Places = new List<Place>();
        public string BookId = "";
        public bool Known;
        public string Problem = "";
        // Guest side
        public int Mine = -1;
        public string MyFile;
        public bool Waiting;
        int _myRev, _sentRev, _savedRev;
        float _nextAsk, _nextSend, _nextStreet, _claimAt;
        string _newName;
        bool _rich;
        public bool CreatingPlace;

        readonly Dictionary<ulong, RemotePlayer> _walkers = new Dictionary<ulong, RemotePlayer>();
        Callback<P2PSessionRequest_t> _cbSession;

        internal Action<CSteamID, byte[], bool> Sender = (to, data, sure) =>
            SteamNetworking.SendP2PPacket(to, data, (uint)data.Length, sure ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable, Channel);

        static Session S { get { return Session.I; } }
        public bool IsHost { get { return Book != null; } }
        public bool IsGuest { get { return S.InGroup && Book == null; } }

        void Awake() { I = this; }

        public void Reset()
        {
            Book = null;
            Places = new List<Place>();
            BookId = Problem = "";
            Known = Waiting = false;
            Mine = -1;
            MyFile = null;
            ClearWalkers();
        }

        public void OpenAsHost(string slot, int count)
        {
            Reset();
            Book = PlaceBook.Open(slot);
            Book.Resize(count);
            Book.Save();
            Places = Book.List;
            BookId = Book.Id;
            Known = true;
        }

        void Update()
        {
            if (_cbSession == null)
            {
                if (!CoopManager.SteamReady) return;
                _cbSession = Callback<P2PSessionRequest_t>.Create(r => { if (Knows(r.m_steamIDRemote)) SteamNetworking.AcceptP2PSessionWithUser(r.m_steamIDRemote); });
            }
            Receive();
            float now = Time.realtimeSinceStartup;
            if (!S.InGroup) { if (_walkers.Count > 0) ClearWalkers(); return; }
            if (IsGuest && !Known && now > _nextAsk) { _nextAsk = now + 2f; Send(S.HostId, Pack(Kind.Hello, null), true); }
            if (Waiting && now > _claimAt + 12f) { Waiting = false; Problem = "The host didn't answer. Try again."; }
            if (IsGuest && MyFile != null && _savedRev < _myRev && (_sentRev < _myRev || now > _nextSend)) { _nextSend = now + 10f; Upload(); }
            TickStreet(now);
        }

        bool Knows(CSteamID id)
        {
            if (Book != null && Book.List.Any(p => p.Owner == id.m_SteamID)) return true;
            if (!S.InGroup) return false;
            int n = SteamMatchmaking.GetNumLobbyMembers(S.Group);
            for (int i = 0; i < n; i++) if (SteamMatchmaking.GetLobbyMemberByIndex(S.Group, i) == id) return true;
            return false;
        }

        void Receive()
        {
            uint size;
            for (int k = 0; k < 100 && SteamNetworking.IsP2PPacketAvailable(out size, Channel); k++)
            {
                var buf = new byte[size];
                CSteamID from;
                if (!SteamNetworking.ReadP2PPacket(buf, size, out size, out from, Channel) || size == 0 || !Knows(from)) continue;
                try { Handle(from, buf); }
                catch (Exception e) { CafeTogetherPlugin.Log.LogWarning("Message: " + e.Message); }
            }
        }

        static byte[] Pack(Kind k, Action<BinaryWriter> body)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)k);
            if (body != null) body(w);
            w.Flush();
            return ms.ToArray();
        }

        void Send(CSteamID to, byte[] data, bool sure) { if (to.IsValid()) Sender(to, data, sure); }

        internal void Handle(CSteamID from, byte[] data)
        {
            var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
            var kind = (Kind)r.ReadByte();
            if (kind == Kind.Street) { OnStreet(from, r.ReadBytes(data.Length - 1)); return; }
            if (IsHost)
            {
                if (kind == Kind.Hello) Send(from, ListMsg(), true);
                else if (kind == Kind.Claim) OnClaim(from, r);
                else if (kind == Kind.Save) OnSave(from, r);
                return;
            }
            // Only the host may tell us about places.
            if (!S.InGroup || from != S.HostId) return;
            if (kind == Kind.List) OnList(r);
            else if (kind == Kind.Grant) OnGrant(r);
            else if (kind == Kind.Deny) { Waiting = false; Problem = r.ReadString(); }
            else if (kind == Kind.Saved) { int i = r.ReadInt32(), rev = r.ReadInt32(); if (i == Mine) _savedRev = Math.Max(_savedRev, rev); }
        }

        // ---------- host ----------

        byte[] ListMsg()
        {
            return Pack(Kind.List, w =>
            {
                w.Write(Book.Id);
                w.Write(Book.List.Count);
                foreach (var p in Book.List) { w.Write(p.Owner); w.Write(p.OwnerName); w.Write(p.Cafe); w.Write(p.Money); w.Write(p.Day); w.Write(p.Rev); }
            });
        }

        void TellAll()
        {
            Book.Save();
            var msg = ListMsg();
            foreach (var m in S.Members) if (!m.Me) Send(m.Id, msg, true);
        }

        void OnClaim(CSteamID from, BinaryReader r)
        {
            int i = r.ReadInt32();
            string name = r.ReadString();
            if (name.Length > 32) name = name.Substring(0, 32);
            int own = Book.List.FindIndex(p => p.Owner == from.m_SteamID);
            if (own >= 0) i = own;
            if (i < 0 || i >= Book.List.Count) { Send(from, Pack(Kind.Deny, w => w.Write("That place doesn't exist.")), true); return; }
            var pl = Book.List[i];
            if (!pl.Free && pl.Owner != from.m_SteamID)
            {
                Send(from, Pack(Kind.Deny, w => w.Write("Someone else has that place.")), true);
                Send(from, ListMsg(), true);
                return;
            }
            bool fresh = pl.Free;
            pl.Owner = from.m_SteamID;
            pl.OwnerName = name;
            TellAll();
            var data = Book.Read(i);
            Send(from, ListMsg(), true);
            Send(from, Pack(Kind.Grant, w => { w.Write(i); w.Write(pl.Rev); w.Write(data == null ? 0 : data.Length); if (data != null) w.Write(data); }), true);
            if (fresh) Session.M.Notify(name + " took a cafe place in your city.");
        }

        void OnSave(CSteamID from, BinaryReader r)
        {
            int i = r.ReadInt32(), rev = r.ReadInt32();
            string cafe = r.ReadString();
            float money = r.ReadSingle();
            int day = r.ReadInt32(), len = r.ReadInt32();
            if (i < 0 || i >= Book.List.Count || len <= 0 || len > MaxSave) return;
            var p = Book.List[i];
            if (p.Owner != from.m_SteamID) return;
            var data = r.ReadBytes(len);
            if (data.Length != len) return;
            if (rev > p.Rev)
            {
                Book.Write(i, data);
                p.Rev = rev;
                p.Cafe = cafe.Length > 40 ? cafe.Substring(0, 40) : cafe;
                p.Money = money;
                p.Day = day;
                TellAll();
            }
            Send(from, Pack(Kind.Saved, w => { w.Write(i); w.Write(rev); }), true);
        }

        // ---------- guest ----------

        void OnList(BinaryReader r)
        {
            string id = r.ReadString();
            int n = r.ReadInt32();
            var l = new List<Place>();
            for (int i = 0; i < n && i < PlaceBook.Max; i++)
                l.Add(new Place { Owner = r.ReadUInt64(), OwnerName = r.ReadString(), Cafe = r.ReadString(), Money = r.ReadSingle(), Day = r.ReadInt32(), Rev = r.ReadInt32() });
            Guid g;
            if (!Guid.TryParse(id, out g)) return;
            BookId = g.ToString("N");
            Places = l;
            Known = true;
        }

        public void Claim(int i, string newName, bool rich)
        {
            Problem = "";
            Waiting = true;
            _claimAt = Time.realtimeSinceStartup;
            _newName = newName;
            _rich = rich;
            Send(S.HostId, Pack(Kind.Claim, w => { w.Write(i); w.Write(SteamFriends.GetPersonaName()); }), true);
        }

        static string RevFile(string f) { return Path.ChangeExtension(f, ".rev"); }

        void OnGrant(BinaryReader r)
        {
            if (!Waiting || !Session.InMenu || Session.M.Online) return;
            int i = r.ReadInt32(), rev = r.ReadInt32(), len = r.ReadInt32();
            if (len > MaxSave) return;
            var data = r.ReadBytes(len);
            Waiting = false;
            Mine = i;
            MyFile = Path.Combine(CoopSaves.Dir, "place_" + BookId + "_" + SteamUser.GetSteamID().m_SteamID + "_" + (i + 1) + ".bin");

            // A newer copy here means the last save never reached the host, so it wins.
            int local = 0;
            if (File.Exists(MyFile) && File.Exists(RevFile(MyFile))) int.TryParse(File.ReadAllText(RevFile(MyFile)), out local);
            if (len > 0 && rev >= local)
            {
                Directory.CreateDirectory(CoopSaves.Dir);
                PlaceBook.Replace(MyFile, data);
                File.WriteAllText(RevFile(MyFile), rev.ToString());
                local = rev;
            }
            _myRev = local;
            _savedRev = _sentRev = rev;

            MainMenu.LobbyOpen = false;
            if (local > 0) S.StartCafe(MyFile, null, false);
            else
            {
                CreatingPlace = true;
                try { S.StartCafe(null, string.IsNullOrEmpty(_newName) ? SteamFriends.GetPersonaName() + "'s Cafe" : _newName, _rich); }
                finally { CreatingPlace = false; }
            }
        }

        // Called whenever the game wrote a co-op cafe to disk.
        public void Saved(string file)
        {
            if (!Path.GetFileName(file).StartsWith("place_")) return;
            // Counted by file, so a save made after leaving the group still beats the host's older copy next time.
            int rev = 0;
            if (File.Exists(RevFile(file))) int.TryParse(File.ReadAllText(RevFile(file)), out rev);
            File.WriteAllText(RevFile(file), (rev + 1).ToString());
            if (file != MyFile) return;
            _myRev = rev + 1;
            if (IsGuest) Upload();
        }

        void Upload()
        {
            if (!File.Exists(MyFile)) return;
            var data = File.ReadAllBytes(MyFile);
            if (data.Length > MaxSave) { CafeTogetherPlugin.Log.LogWarning("This place is too big to store with the host."); _sentRev = _savedRev = _myRev; return; }
            _sentRev = _myRev;
            _nextSend = Time.realtimeSinceStartup + 10f;
            string cafe = "";
            float money = 0;
            foreach (var e in SaveTransfer.Deserialize(data)) { if (e.Key == "cafename") cafe = e.S ?? ""; else if (e.Key == "money") money = e.F; }
            int day = CoopManager.InGame ? TimerManager.Instance.day : (Mine < Places.Count ? Places[Mine].Day : 0);
            Send(S.HostId, Pack(Kind.Save, w => { w.Write(Mine); w.Write(_myRev); w.Write(cafe); w.Write(money); w.Write(day); w.Write(data.Length); w.Write(data); }), true);
        }

        // ---------- the streets ----------

        // The big cafe building is every player's own cafe, so whoever is inside it is not "in the street".
        internal static bool InsideCafe(Vector3 p)
        {
            float x = p.x - 54f, z = p.z - 117.4f;
            float along = -0.28f * x + 0.96f * z, across = 0.96f * x + 0.28f * z;
            return along > 0f && across > -15f && across < 4.5f;
        }

        void TickStreet(float now)
        {
            bool here = CoopManager.InGame && !S.Visiting;
            if (!here) { if (_walkers.Count > 0) ClearWalkers(); return; }
            foreach (var id in _walkers.Where(w => now - w.Value.LastAt > 2.5f || w.Value.Root == null).Select(w => w.Key).ToList()) { _walkers[id].Destroy(); _walkers.Remove(id); }
            if (now < _nextStreet || S.Members.Count < 2) return;
            _nextStreet = now + 0.1f;
            var st = AvatarState.Capture();
            if (!st.HasValue || InsideCafe(st.Value.Pos)) return;
            var v = st.Value;
            v.HeldSlot = -1;
            var inner = v.Write(new Writer((Msg)4)).Done();
            var msg = Pack(Kind.Street, w => w.Write(inner));
            foreach (var m in S.Members) if (!m.Me && m.State == "open") Send(m.Id, msg, false);
        }

        internal void OnStreet(CSteamID from, byte[] data)
        {
            if (!CoopManager.InGame || S.Visiting) return;
            // While they visit this cafe, the co-op mod already shows them.
            var r = new Reader(data);
            var st = AvatarState.Read(r);
            RemotePlayer p;
            if (!_walkers.TryGetValue(from.m_SteamID, out p) || p.Root == null)
            {
                p = new RemotePlayer(100 + (int)(from.m_SteamID % 1000), SteamFriends.GetFriendPersonaName(from));
                _walkers[from.m_SteamID] = p;
            }
            p.SetState(st);
        }

        internal int Walkers { get { return _walkers.Count; } }

        void ClearWalkers()
        {
            foreach (var w in _walkers.Values) w.Destroy();
            _walkers.Clear();
        }
    }

    // The shop fronts in the city, one per place.
    public class Storefronts : MonoBehaviour
    {
        public static Storefronts I;

        class Front
        {
            public GameObject Root;
            public TextMesh Name, Sub;
            public Renderer Window;
            public Light Lamp;
            public Vector3 Door;
        }

        // Measured flat walls with walkable ground in front: position, direction the wall faces.
        static readonly Vector3[] Spots = { new Vector3(64.5f, -3f, 121.6f), new Vector3(27.8f, -2.9f, 90f), new Vector3(79f, -0.1f, 88.7f) };
        static readonly Vector3[] Faces = { Vector3.right, Vector3.forward, Vector3.right };
        static readonly Color[] Paint = { new Color(0.10f, 0.33f, 0.36f), new Color(0.42f, 0.13f, 0.12f), new Color(0.35f, 0.26f, 0.08f) };

        readonly List<Front> _fronts = new List<Front>();
        Member _near;
        bool _nearHome;
        string _hint = "";
        float _next;
        GUIStyle _style;

        void Awake() { I = this; }

        void Update()
        {
            bool want = CoopManager.InGame && Session.I.InGroup && PlaceNet.I.Known;
            _fronts.RemoveAll(f => f.Root == null);
            if (!want) { Clear(); return; }
            if (_fronts.Count != PlaceNet.I.Places.Count)
            {
                Clear();
                for (int i = 0; i < PlaceNet.I.Places.Count; i++) _fronts.Add(Build(i));
                _next = 0f;
            }
            if (Time.realtimeSinceStartup > _next) { _next = Time.realtimeSinceStartup + 0.25f; Refresh(); }
            if (_hint != "" && !Screens.I.PanelOpen && Input.GetKeyDown(KeyCode.E))
            {
                if (_nearHome) Session.I.ComeBack();
                else if (_near != null) Session.I.Visit(_near);
            }
        }

        // Whose cafe is behind front i. The big building always belongs to the owner of the world we are in,
        // so the front with that owner's number leads to the host instead.
        Member Behind(int i, out Place place)
        {
            var S = Session.I;
            place = PlaceNet.I.Places[i];
            ulong world = S.Visiting ? S.VisitId : SteamUser.GetSteamID().m_SteamID;
            ulong who = place.Owner;
            if (who != 0 && who == world) { who = S.HostId.m_SteamID; place = null; }
            return who == 0 ? null : S.Members.FirstOrDefault(m => m.Id.m_SteamID == who);
        }

        void Refresh()
        {
            var S = Session.I;
            _near = null;
            _nearHome = false;
            _hint = "";
            var cam = Camera.main;
            for (int i = 0; i < _fronts.Count; i++)
            {
                var f = _fronts[i];
                Place p;
                var m = Behind(i, out p);
                string name, sub;
                bool open = false;
                if (m != null)
                {
                    open = m.World != 0 || m.Me;
                    name = string.IsNullOrEmpty(m.Cafe) ? m.Name + "'s Cafe" : m.Cafe;
                    sub = m.Name + (open ? "  -  OPEN" : "  -  CLOSED");
                }
                else if (p != null && p.Free) { name = "FREE PLACE"; sub = "Invite a friend (F8)"; }
                else if (p != null) { name = p.Cafe == "" ? p.OwnerName + "'s Cafe" : p.Cafe; sub = p.OwnerName + "  -  AWAY"; }
                else { name = "CLOSED"; sub = "The host is away"; }
                Fit(f.Name, name, 22);
                Fit(f.Sub, sub, 34);
                f.Window.material.color = open ? new Color(1f, 0.82f, 0.5f) : new Color(0.07f, 0.08f, 0.1f);
                f.Lamp.intensity = open ? 1.6f : 0.7f;

                if (cam == null || (cam.transform.position - f.Door - Vector3.up * 1.6f).magnitude > 2.4f) continue;
                if (m != null && m.Me) { _nearHome = true; _hint = "E   Back to my cafe"; }
                else if (S.Visiting) _hint = "Go back to your own cafe first (F8)";
                else if (m != null && open) { _near = m; _hint = "E   Visit " + m.Name; }
                else _hint = p != null && p.Free ? "This place is free. Press F8 to invite a friend." : "Nobody is home right now";
            }
        }

        static void Fit(TextMesh t, string s, int max)
        {
            s = (s ?? "").Replace("<", "").Replace(">", "");
            if (s.Length > max) s = s.Substring(0, max - 1) + "…";
            if (t.text != s) t.text = s;
        }

        void Clear()
        {
            foreach (var f in _fronts) if (f.Root != null) Destroy(f.Root);
            _fronts.Clear();
            _near = null;
            _nearHome = false;
            _hint = "";
        }

        static Shader _lit;
        static Material Lit(Color c)
        {
            if (_lit == null)
            {
                var sign = FindObjectOfType<DoorSign>();
                _lit = Shader.Find("Standard");
                if (_lit == null && sign != null) _lit = sign.GetComponentInChildren<Renderer>().sharedMaterial.shader;
            }
            var m = new Material(_lit) { color = c };
            if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.25f);
            return m;
        }

        static Renderer Box(Transform root, string name, Vector3 at, Vector3 size, Material mat, bool solid)
        {
            var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
            g.name = name;
            g.transform.SetParent(root, false);
            g.transform.localPosition = at;
            g.transform.localScale = size;
            if (!solid) Destroy(g.GetComponent<Collider>());
            var r = g.GetComponent<Renderer>();
            r.sharedMaterial = mat;
            return r;
        }

        static TextMesh Text(Transform root, Vector3 at, float size, Color c)
        {
            var g = new GameObject("text");
            g.transform.SetParent(root, false);
            g.transform.localPosition = at;
            // TextMesh reads from behind its forward direction.
            g.transform.localRotation = Quaternion.Euler(0, 180, 0);
            var t = g.AddComponent<TextMesh>();
            var font = MainMenu.GameFont ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
            t.font = font;
            t.fontSize = 64;
            t.characterSize = size;
            t.anchor = TextAnchor.MiddleCenter;
            t.color = c;
            g.GetComponent<MeshRenderer>().sharedMaterial = font.material;
            return t;
        }

        static Front Build(int i)
        {
            var f = new Front { Root = new GameObject("CafeTogether_Place" + (i + 1)) };
            var t = f.Root.transform;
            t.position = Spots[i];
            t.rotation = Quaternion.LookRotation(Faces[i]);
            f.Door = Spots[i] + Faces[i] * 0.6f + t.right * 0.85f;
            var paint = Lit(Paint[i]);
            var trim = Lit(Paint[i] * 0.45f);
            var dark = Lit(new Color(0.05f, 0.05f, 0.06f));
            var brass = Lit(new Color(0.8f, 0.62f, 0.25f));

            Box(t, "back", new Vector3(0, 1.5f, 0.1f), new Vector3(3.6f, 3.4f, 0.3f), paint, true);
            Box(t, "base", new Vector3(-0.6f, 0.3f, 0.28f), new Vector3(2.1f, 0.7f, 0.12f), trim, false);
            Box(t, "pillarL", new Vector3(-1.72f, 1.5f, 0.3f), new Vector3(0.18f, 3.4f, 0.18f), trim, false);
            Box(t, "pillarR", new Vector3(1.72f, 1.5f, 0.3f), new Vector3(0.18f, 3.4f, 0.18f), trim, false);
            // Door
            Box(t, "doorFrame", new Vector3(0.95f, 1.08f, 0.27f), new Vector3(1.12f, 2.24f, 0.08f), trim, false);
            Box(t, "door", new Vector3(0.95f, 1.04f, 0.31f), new Vector3(0.94f, 2.08f, 0.06f), dark, false);
            Box(t, "handle", new Vector3(0.6f, 1.02f, 0.37f), new Vector3(0.05f, 0.3f, 0.06f), brass, false);
            // Window
            var glow = new Material(Shader.Find("Sprites/Default"));
            Box(t, "windowFrame", new Vector3(-0.62f, 1.37f, 0.27f), new Vector3(1.9f, 1.42f, 0.08f), trim, false);
            f.Window = Box(t, "window", new Vector3(-0.62f, 1.37f, 0.32f), new Vector3(1.74f, 1.26f, 0.02f), glow, false);
            Box(t, "barV", new Vector3(-0.62f, 1.37f, 0.34f), new Vector3(0.05f, 1.26f, 0.03f), trim, false);
            Box(t, "desk", new Vector3(-0.62f, 0.93f, 0.335f), new Vector3(1.6f, 0.05f, 0.01f), dark, false);
            for (int k = 0; k < 3; k++)
            {
                float x = -1.2f + k * 0.58f + (k > 0 ? 0.0f : 0f);
                Box(t, "screen", new Vector3(x, 1.18f, 0.336f), new Vector3(0.36f, 0.25f, 0.01f), dark, false);
                Box(t, "stand", new Vector3(x, 1.0f, 0.336f), new Vector3(0.05f, 0.12f, 0.01f), dark, false);
            }
            // Awning
            var awn = Box(t, "awning", new Vector3(0, 2.33f, 0.62f), new Vector3(3.5f, 0.06f, 0.8f), trim, false);
            awn.transform.localRotation = Quaternion.Euler(16, 0, 0);
            // Sign
            Box(t, "sign", new Vector3(0, 2.82f, 0.32f), new Vector3(3.3f, 0.66f, 0.12f), dark, false);
            f.Name = Text(t, new Vector3(0, 2.92f, 0.39f), 0.042f, new Color(1f, 0.8f, 0.16f));
            f.Sub = Text(t, new Vector3(0, 2.63f, 0.39f), 0.022f, new Color(0.85f, 0.87f, 0.9f));

            var lg = new GameObject("lamp");
            lg.transform.SetParent(t, false);
            lg.transform.localPosition = new Vector3(0, 2.6f, 1.7f);
            f.Lamp = lg.AddComponent<Light>();
            f.Lamp.type = LightType.Point;
            f.Lamp.range = 6f;
            f.Lamp.color = new Color(1f, 0.86f, 0.66f);
            return f;
        }

        void OnGUI()
        {
            if (_hint == "" || Screens.I.PanelOpen) return;
            float s = Screen.height / 1080f;
            if (_style == null) _style = new GUIStyle { font = MainMenu.GameFont, alignment = TextAnchor.MiddleCenter };
            _style.fontSize = Mathf.RoundToInt(32 * s);
            var r = new Rect(0, Screen.height * 0.68f, Screen.width, 60 * s);
            _style.normal.textColor = new Color(0, 0, 0, 0.8f);
            GUI.Label(new Rect(r.x + 2 * s, r.y + 2 * s, r.width, r.height), _hint, _style);
            _style.normal.textColor = new Color(1f, 0.8f, 0.16f);
            GUI.Label(r, _hint, _style);
        }
    }
}
