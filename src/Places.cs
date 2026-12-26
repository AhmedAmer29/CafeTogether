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
        string LookFile(int i) { return Path.Combine(_dir, "place" + (i + 1) + ".look"); }
        public byte[] ReadLook(int i) { return File.Exists(LookFile(i)) ? File.ReadAllBytes(LookFile(i)) : null; }
        public void WriteLook(int i, byte[] data) { Directory.CreateDirectory(_dir); Replace(LookFile(i), data); }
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
        enum Kind : byte { Hello = 1, List, Claim, Grant, Deny, Save, Saved, OldStreet, Look, Walk, Watch, People }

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
        // How everyone's cafe looks, by owner.
        public readonly Dictionary<ulong, Look> Looks = new Dictionary<ulong, Look>();
        readonly Dictionary<ulong, byte[]> _lookData = new Dictionary<ulong, byte[]>();
        readonly Dictionary<ulong, float> _watchers = new Dictionary<ulong, float>();
        readonly Dictionary<ulong, float> _asked = new Dictionary<ulong, float>();
        float _nextLook, _nextPeople;
        byte[] _myLook;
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
            Looks.Clear(); _lookData.Clear(); _watchers.Clear(); _asked.Clear(); _myLook = null;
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
            for (int i = 0; i < Book.List.Count; i++)
            {
                if (Book.List[i].Free) continue;
                var d = Book.ReadLook(i);
                Look l = d == null ? null : Look.Unpack(d);
                if (l == null && (d = Book.Read(i)) != null)
                {
                    try { l = Look.FromSave(d); d = l.Pack(); }
                    catch (Exception e) { CafeTogetherPlugin.Log.LogWarning("Place " + (i + 1) + ": " + e.Message); l = null; }
                }
                if (l != null) { Looks[Book.List[i].Owner] = l; _lookData[Book.List[i].Owner] = d; }
            }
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
            TickLook(now);
            TickPeople(now);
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
            if (kind == Kind.Walk) { OnWalk(from, r.ReadUInt64(), r.ReadBytes(data.Length - 9)); return; }
            if (kind == Kind.Watch) { if (_watchers.Count < 8 || _watchers.ContainsKey(from.m_SteamID)) _watchers[from.m_SteamID] = Time.realtimeSinceStartup; return; }
            if (kind == Kind.People) { OnPeople(from, r); return; }
            if (IsHost)
            {
                if (kind == Kind.Hello)
                {
                    Send(from, ListMsg(), true);
                    foreach (var l in _lookData) Send(from, LookMsg(l.Key, l.Value), true);
                }
                else if (kind == Kind.Look)
                {
                    // Everyone may only describe their own cafe.
                    r.ReadUInt64();
                    int i = Book.List.FindIndex(q => q.Owner == from.m_SteamID);
                    if (i < 0) return;
                    var d = r.ReadBytes(data.Length - 9);
                    if (!Keep(from.m_SteamID, d)) return;
                    Book.WriteLook(i, d);
                    foreach (var m in S.Members) if (!m.Me && m.Id != from) Send(m.Id, LookMsg(from.m_SteamID, d), true);
                }
                else if (kind == Kind.Claim) OnClaim(from, r);
                else if (kind == Kind.Save) OnSave(from, r);
                return;
            }
            // Only the host may tell us about places.
            if (!S.InGroup || from != S.HostId) return;
            if (kind == Kind.Look) { ulong o = r.ReadUInt64(); if (o != SteamUser.GetSteamID().m_SteamID) Keep(o, r.ReadBytes(data.Length - 9)); }
            else if (kind == Kind.List) OnList(r);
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

        // Everyone's own cafe is the big building in their own city, and a copy on Cafe Street in the others' cities.
        // So a position is sent together with whose cafe it is in (0 is the street), and placed again on arrival.
        internal static bool InsideCafe(Vector3 p) { return Look.Inside(p); }

        void TickStreet(float now)
        {
            bool here = CoopManager.InGame && !S.Visiting;
            if (!here) { if (_walkers.Count > 0) ClearWalkers(); return; }
            foreach (var id in _walkers.Where(w => now - w.Value.LastAt > 2.5f || w.Value.Root == null).Select(w => w.Key).ToList()) { _walkers[id].Destroy(); _walkers.Remove(id); }
            if (now < _nextStreet || S.Members.Count < 2) return;
            _nextStreet = now + 0.1f;
            var msg = WalkMsg();
            if (msg != null) foreach (var m in S.Members) if (!m.Me && m.State == "open") Send(m.Id, msg, false);
        }

        internal byte[] WalkMsg()
        {
            var st = AvatarState.Capture();
            if (!st.HasValue) return null;
            var v = st.Value;
            v.HeldSlot = -1;
            ulong zone = 0;
            var copy = CafeStreet.I.Around(v.Pos);
            if (InsideCafe(v.Pos)) zone = SteamUser.GetSteamID().m_SteamID;
            else if (copy != null && copy.Shows != 0) { zone = copy.Shows; v.Pos = copy.In(v.Pos); v.Yaw -= copy.YawOut; }
            var inner = v.Write(new Writer((Msg)4)).Done();
            return Pack(Kind.Walk, w => { w.Write(zone); w.Write(inner); });
        }

        internal void OnWalk(CSteamID from, ulong zone, byte[] data)
        {
            if (!CoopManager.InGame || S.Visiting) return;
            // While they visit this cafe, the co-op mod already shows them.
            var r = new Reader(data);
            var st = AvatarState.Read(r);
            if (zone != 0 && zone != SteamUser.GetSteamID().m_SteamID)
            {
                var copy = CafeStreet.I.Of(zone);
                if (copy == null) return;
                st.Pos = copy.Out(st.Pos);
                st.Yaw += copy.YawOut;
            }
            RemotePlayer p;
            if (!_walkers.TryGetValue(from.m_SteamID, out p) || p.Root == null)
            {
                p = new RemotePlayer(100 + (int)(from.m_SteamID % 1000), SteamFriends.GetFriendPersonaName(from));
                _walkers[from.m_SteamID] = p;
            }
            p.SetState(st);
        }
        internal IEnumerable<Vector3> WalkerSpots() { return _walkers.Values.Where(w => w.Root != null).Select(w => w.Root.transform.position); }

        // ---------- how the cafes look ----------

        static byte[] LookMsg(ulong owner, byte[] d) { return Pack(Kind.Look, w => { w.Write(owner); w.Write(d); }); }

        bool Keep(ulong owner, byte[] d)
        {
            if (d.Length > 100 * 1024 || Looks.Count > 16) return false;
            var l = Look.Unpack(d);
            if (l == null) return false;
            Looks[owner] = l;
            _lookData[owner] = d;
            return true;
        }

        void TickLook(float now)
        {
            if (now < _nextLook) return;
            _nextLook = now + 3f;
            if (!CoopManager.InGame || S.Visiting || !Session.M.IsHost || !Known) return;
            var d = Look.Capture().Pack();
            if (_myLook != null && d.SequenceEqual(_myLook)) return;
            _myLook = d;
            ulong me = SteamUser.GetSteamID().m_SteamID;
            Keep(me, d);
            var msg = LookMsg(me, d);
            if (!IsHost) Send(S.HostId, msg, true);
            else foreach (var m in S.Members) if (!m.Me) Send(m.Id, msg, true);
        }

        // ---------- customers, only for friends who are close enough to see them ----------

        internal void Watch(CSteamID owner)
        {
            float t;
            float now = Time.realtimeSinceStartup;
            if (_asked.TryGetValue(owner.m_SteamID, out t) && now < t) return;
            _asked[owner.m_SteamID] = now + 1.5f;
            Send(owner, Pack(Kind.Watch, null), true);
        }

        static readonly System.Reflection.PropertyInfo NpcList = HarmonyLib.AccessTools.Property(typeof(CoopManager), "Npcs");
        static readonly Type NpcType = HarmonyLib.AccessTools.Inner(typeof(CoopManager), "Npc");
        static readonly System.Reflection.FieldInfo NpcAi = HarmonyLib.AccessTools.Field(NpcType, "Ai"), NpcAnim = HarmonyLib.AccessTools.Field(NpcType, "Anim");
        static List<object> Npcs() { return ((System.Collections.IEnumerable)NpcList.GetValue(Session.M, null)).Cast<object>().ToList(); }

        void TickPeople(float now)
        {
            if (now < _nextPeople) return;
            _nextPeople = now + 0.15f;
            if (_watchers.Count == 0 || !CoopManager.InGame || S.Visiting || !Session.M.IsHost) return;
            foreach (var w in _watchers.Where(q => now - q.Value > 5f).Select(q => q.Key).ToList()) _watchers.Remove(w);
            var msg = PeopleMsg();
            foreach (var w in _watchers.Keys) Send(new CSteamID(w), msg, false);
        }

        internal byte[] PeopleMsg()
        {
            var all = Npcs();
            return Pack(Kind.People, w =>
            {
                int n = 0;
                for (int i = 0; i < all.Count && i < 255 && n < 30; i++)
                {
                    var ai = NpcAi.GetValue(all[i]) as Behaviour;
                    if (ai == null || !ai.gameObject.activeInHierarchy || !InsideCafe(ai.transform.position)) continue;
                    var an = NpcAnim.GetValue(all[i]) as Animator;
                    if (an != null && !an.enabled) continue;
                    int hash = 0, bools = 0; float time = 0;
                    if (an != null && an.isActiveAndEnabled && an.runtimeAnimatorController != null)
                    {
                        var st = an.GetCurrentAnimatorStateInfo(0);
                        hash = st.fullPathHash; time = st.normalizedTime;
                        int b = 0;
                        foreach (var a in an.parameters) if (a.type == AnimatorControllerParameterType.Bool && b < 30) { if (an.GetBool(a.nameHash)) bools |= 1 << b; b++; }
                    }
                    var p = ai.transform.position;
                    w.Write((byte)i); w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(ai.transform.eulerAngles.y); w.Write(hash); w.Write(time); w.Write(bools);
                    n++;
                }
            });
        }

        internal void OnPeople(CSteamID from, BinaryReader r)
        {
            if (!CoopManager.InGame || S.Visiting) return;
            var copy = CafeStreet.I.Of(from.m_SteamID);
            if (copy == null) return;
            var all = Npcs();
            for (int n = 0; n < 30 && r.BaseStream.Position + 29 <= r.BaseStream.Length; n++)
            {
                int i = r.ReadByte();
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                float yaw = r.ReadSingle(); int hash = r.ReadInt32(); float time = r.ReadSingle(); int bools = r.ReadInt32();
                if (i >= all.Count || !InsideCafe(pos) || float.IsNaN(yaw) || float.IsNaN(time) || float.IsInfinity(yaw) || float.IsInfinity(time)) continue;
                var ai = NpcAi.GetValue(all[i]) as Behaviour;
                if (ai != null) copy.Customer(i, ai, pos, yaw, hash, Mathf.Abs(time), bools);
            }
        }

        internal int Walkers { get { return _walkers.Count; } }

        void ClearWalkers()
        {
            foreach (var w in _walkers.Values) w.Destroy();
            _walkers.Clear();
        }
    }

    // Cafe Street, and what to do at each friend's cafe.
    public class CafeStreet : MonoBehaviour
    {
        public static CafeStreet I;

        GameObject _street;
        readonly List<CafeCopy> _cafes = new List<CafeCopy>();
        bool _building;
        Member _near;
        bool _nearHome, _told;
        string _hint = "";
        float _next;
        GUIStyle _style;

        void Awake() { I = this; }
        internal List<CafeCopy> Cafes { get { return _cafes; } }
        internal bool Ready { get { return _street != null && !_building && _cafes.Count == PlaceNet.I.Places.Count; } }
        internal string Hint { get { return _hint; } }

        // The copy that shows this player's cafe.
        internal CafeCopy Of(ulong who) { return who == 0 ? null : _cafes.FirstOrDefault(c => c.Shows == who); }
        internal CafeCopy Around(Vector3 p) { return _cafes.FirstOrDefault(c => Look.Inside(c.In(p))); }

        void Update()
        {
            bool want = CoopManager.InGame && Session.I.InGroup && PlaceNet.I.Known;
            if (_street == null && _cafes.Count > 0) { foreach (var c in _cafes) c.Destroy(); _cafes.Clear(); }
            if (!want) { Clear(); Rescue(); return; }
            if (_street == null) Rescue();
            if (!_building && (_street == null || _cafes.Count != PlaceNet.I.Places.Count)) StartCoroutine(Build());
            if (_building) return;
            if (Time.realtimeSinceStartup > _next) { _next = Time.realtimeSinceStartup + 0.25f; Refresh(); }
            var cam = Camera.main;
            // The street can only be seen from the south of the city.
            bool show = cam == null || cam.transform.position.z < 75f;
            if (_street.activeSelf != show) { _street.SetActive(show); foreach (var c in _cafes) c.Top.SetActive(show); }
            bool open = cam != null && show && ThroughPassage(cam.transform.position);
            if (cam != null && cam != _seeing) { See(); if (open) { _seeing = cam; _sawBefore = cam.useOcclusionCulling; cam.useOcclusionCulling = false; } }
            else if (_seeing != null && !open) See();
            if (cam != null && show) foreach (var c in _cafes) c.Tick(cam.transform.position - Vector3.up * 1.6f, PlaceNet.I.WalkerSpots());
            if (_hint != "" && !Screens.I.PanelOpen && Input.GetKeyDown(KeyCode.E))
            {
                if (_nearHome) Session.I.ComeBack();
                else if (_near != null) Session.I.Visit(_near);
            }
        }

        // The game still counts the wall that is now the passage. On the street side of it that has to be off,
        // or the city behind the passage is missing.
        internal static bool ThroughPassage(Vector3 p) { return p.z < 54f && p.z > 44f && p.x > 52f && p.x < 65f && p.y < 20f; }
        Camera _seeing;
        bool _sawBefore;
        void See() { if (_seeing != null) _seeing.useOcclusionCulling = _sawBefore; _seeing = null; }

        // Spread over a few frames, so the game doesn't freeze for long.
        System.Collections.IEnumerator Build()
        {
            _building = true;
            // Cafes that are already there stay, someone may be standing in one.
            while (_cafes.Count > PlaceNet.I.Places.Count) { _cafes[_cafes.Count - 1].Destroy(); _cafes.RemoveAt(_cafes.Count - 1); }
            yield return null;
            try { if (_street == null) _street = Street.Build(); }
            catch (Exception e) { CafeTogetherPlugin.Log.LogError("Cafe Street: " + e); if (_street == null) _street = new GameObject("CafeTogether_Street"); }
            for (int i = _cafes.Count; i < PlaceNet.I.Places.Count && i < Street.Doors.Length; i++)
            {
                yield return null;
                if (_street == null || !CoopManager.InGame) break;
                try { _cafes.Add(new CafeCopy(i)); }
                catch (Exception e) { CafeTogetherPlugin.Log.LogError("Cafe " + (i + 1) + ": " + e); break; }
            }
            _building = false;
            _next = 0f;
            if (!_told && !Session.I.Visiting) { _told = true; Session.M.Notify("Your friends' cafes are on Cafe Street, at the south end of the city."); }
        }

        // Whose cafe is at place i. The big building always belongs to the owner of the world we are in,
        // so the place with that owner's number leads to the host instead.
        Member Behind(int i, out Place place, out ulong who)
        {
            var S = Session.I;
            place = PlaceNet.I.Places[i];
            ulong world = S.Visiting ? S.VisitId : SteamUser.GetSteamID().m_SteamID;
            ulong id = place.Owner;
            if (id != 0 && id == world) { id = S.HostId.m_SteamID; place = null; }
            who = id;
            return id == 0 ? null : S.Members.FirstOrDefault(m => m.Id.m_SteamID == id);
        }

        void Refresh()
        {
            var S = Session.I;
            _near = null;
            _nearHome = false;
            _hint = "";
            var cam = Camera.main;
            for (int i = 0; i < _cafes.Count && i < PlaceNet.I.Places.Count; i++)
            {
                var c = _cafes[i];
                Place p;
                ulong who;
                var m = Behind(i, out p, out who);
                Look look;
                PlaceNet.I.Looks.TryGetValue(who, out look);
                bool here = m != null && (m.World != 0 || m.Me);
                string name = m != null && !string.IsNullOrEmpty(m.Cafe) ? m.Cafe : p != null && p.Cafe != "" ? p.Cafe : look != null && look.Name != "" ? look.Name : who != 0 ? (m != null ? m.Name : p != null ? p.OwnerName : "") + "'s Cafe" : "For Rent";
                bool canEnter = look != null && (here || m != null);
                c.Show(who, look, Clean(name), here && (look == null || look.Open), canEnter);

                if (cam == null) continue;
                var eye = cam.transform.position;
                float d = (eye - Street.Doors[i] - Vector3.up * 1.6f).magnitude;
                bool inside = Look.Inside(c.In(eye - Vector3.up * 1.4f));
                if (d > 60f && !inside) continue;
                if (d < 40f && here && !m.Me && !S.Visiting) PlaceNet.I.Watch(m.Id);
                if (m != null && m.Me) { if (d < 3.4f || inside) { _nearHome = S.Visiting; _hint = S.Visiting ? "E   Back to my cafe" : ""; } continue; }
                if (inside)
                {
                    if ((eye - c.Out(DeskAt)).magnitude > 2.6f) continue;
                    if (S.Visiting) _hint = "Go back to your own cafe first (F8)";
                    else if (here) { _near = m; _hint = "E   Work here with " + m.Name; }
                    continue;
                }
                if (d > 4f) continue;
                if (here || m != null) _hint = canEnter ? name + ", run by " + m.Name + ". Come in!" : m.Name + " is just opening up...";
                else if (p != null && p.Free) _hint = "This cafe is free. Press F8 to invite a friend.";
                else _hint = p != null ? p.OwnerName + " is away. The cafe is locked." : "The host is away. The cafe is locked.";
            }
        }
        // The front desk in the real cafe.
        internal static readonly Vector3 DeskAt = new Vector3(51.6f, -1.4f, 121.4f);

        static string Clean(string s)
        {
            s = (s ?? "").Replace("<", "").Replace(">", "");
            return s.Length > 24 ? s.Substring(0, 23) + "…" : s;
        }

        // Without the street there is no ground there. Puts the player back in the city.
        internal void Rescue()
        {
            if (!CoopManager.InGame || Camera.main == null) return;
            var p = Camera.main.transform.position;
            if (p.x > Street.East || p.z > Street.North) return;
            var body = Camera.main.GetComponentInParent<CharacterController>();
            if (body == null) return;
            bool on = body.enabled;
            body.enabled = false;
            body.transform.position = new Vector3(70f, 0.3f, 51.5f);
            body.enabled = on;
        }

        internal void Clear()
        {
            _hint = "";
            _near = null;
            _nearHome = false;
            if (!CoopManager.InGame) _told = _told && Session.I.InGroup;
            if (_building || _street == null && _cafes.Count == 0) return;
            foreach (var c in _cafes) c.Destroy();
            _cafes.Clear();
            See();
            if (_street != null) { Street.Close(); Destroy(_street); _street = null; }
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
