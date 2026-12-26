using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using ICSCoop;
using Steamworks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

namespace CafeTogether
{
    // Add-on for the ICSCoop mod. It does not change ICSCoop's own file.
    [BepInPlugin("ahmed.cafetogether", "Cafe Together", Version)]
    [BepInDependency("com.icscoop.multiplayer")]
    public class CafeTogetherPlugin : BaseUnityPlugin
    {
        public const string Version = "0.3.0";
        public static ManualLogSource Log;

        void Awake()
        {
            Log = Logger;
            var go = new GameObject("CafeTogether");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Session>();
            go.AddComponent<Screens>();
            go.AddComponent<PlaceNet>();
            go.AddComponent<CafeStreet>();
#if TEST
            go.AddComponent<SelfTest>();
#endif
            Harmony.CreateAndPatchAll(typeof(Hooks), "ahmed.cafetogether");
            Log.LogInfo("Cafe Together " + Version + " loaded.");
        }
    }

    public enum PlayMode { Shared, Own }

    public class Member
    {
        public CSteamID Id;
        public string Name, Cafe, State;
        public float Money;
        public int Day;
        public ulong World;
        public bool Me;
    }

    // Who is in the group, and moving between cafes.
    //
    // "Shared" is ICSCoop's normal co-op.
    // "Own" is a city with several cafes. A visible Steam group lobby holds everyone, while each player
    // also hosts their own cafe through ICSCoop in an invisible lobby. Visiting means joining a friend's
    // cafe lobby. The friends' cafes are places stored in the host's save (see Places.cs).
    // Every change of cafe goes through the main menu scene, because that is where ICSCoop
    // stores the current co-op cafe and puts the player's own save back.
    public class Session : MonoBehaviour
    {
        public static Session I;
        public static CoopManager M { get { return CoopManager.I; } }

        public PlayMode Mode = PlayMode.Shared;
        public CSteamID Group = CSteamID.Nil;
        public bool Visiting;
        public string VisitName = "";
        public ulong VisitId;
        public CSteamID HostId = CSteamID.Nil;
        public int PlaceCount = PlaceBook.Max;
        public bool OpenToFriends = true;
        public bool AutoInvite;
        public List<Member> Members = new List<Member>();

        public CSteamID InviteLobby = CSteamID.Nil;
        public string InviteFrom = "";
        public float InviteUntil;

        internal bool MakingGroup;
        string _homeSlot;
        ulong _joinTarget;
        float _menuSince, _joinDeadline, _nextTick, _groupRetry;
        readonly Dictionary<string, string> _sent = new Dictionary<string, string>();
        Callback<LobbyInvite_t> _cbInvite;
        CallResult<LobbyCreated_t> _crGroup;

        static readonly FieldInfo LobbyField = AccessTools.Field(typeof(CoopManager), "_lobby");
        static readonly FieldInfo PendingHostField = AccessTools.Field(typeof(CoopManager), "_pendingHost");
        static readonly MethodInfo MoneyGet = AccessTools.PropertyGetter(typeof(CoopManager), "Money");

        public static CSteamID WorldLobby { get { return M == null ? CSteamID.Nil : (CSteamID)LobbyField.GetValue(M); } }
        public bool InGroup { get { return Group.IsValid(); } }
        public CSteamID InviteTarget { get { return Mode == PlayMode.Own ? Group : WorldLobby; } }
        public static bool InMenu { get { return SceneManager.GetActiveScene().buildIndex == 0; } }
        public bool Busy { get { return _joinTarget != 0 || Visiting && InMenu; } }

        void Awake() { I = this; SceneManager.sceneLoaded += (s, m) => { _menuSince = Time.realtimeSinceStartup; }; }

        void Update()
        {
            if (M == null) return;
            float now = Time.realtimeSinceStartup;
            if (_cbInvite == null && now > _nextTick && CoopManager.SteamReady)
            {
                _cbInvite = Callback<LobbyInvite_t>.Create(OnInvite);
                _crGroup = CallResult<LobbyCreated_t>.Create(OnGroupCreated);
            }
            if (InMenu) TickMenu(now);
            if (now < _nextTick) return;
            _nextTick = now + 2f;
            if (_cbInvite != null) TickGroup(now);
        }

        // ---------- moving between cafes ----------

        void TickMenu(float now)
        {
            if (now - _menuSince < 1.5f || FindObjectOfType<MenuManager>() == null) return;
            if (_joinTarget != 0)
            {
                var id = new CSteamID(_joinTarget);
                _joinTarget = 0;
                _joinDeadline = now + 12f;
                M.JoinSteamLobbyPublic(id);
                return;
            }
            if (!Visiting || now < _joinDeadline) return;
            if (M.Online)
            {
                // Connected but the friend's cafe never arrived.
                if (!M.Handshaken && now > _joinDeadline + 25f && now - _menuSince > 37f) M.Disconnect("no answer", true, false);
                return;
            }
            GoHome();
        }

        public void RequestJoin(CSteamID lobby)
        {
            InviteLobby = CSteamID.Nil;
            if (lobby == Group || lobby == WorldLobby) return;
            LeaveGroup();
            Travel(lobby);
        }

        void Travel(CSteamID lobby)
        {
            _joinTarget = lobby.m_SteamID;
            if (!InMenu) ToMenu("changing cafe");
            else if (M.Online) M.Disconnect("changing cafe", true, false);
        }

        void ToMenu(string why)
        {
            Screens.I.ClosePanel(false);
            if (CoopManager.InGame && !M.IsClient)
            {
                if (M.OwnsWorldSave) M.SaveWorldNow(why);
                else
                {
                    try { ItemSaverManager.Instance.SaveAllItem(); PlayerPrefs.Save(); }
                    catch (Exception e) { CafeTogetherPlugin.Log.LogWarning("Solo save: " + e.Message); }
                }
            }
            if (M.Online) M.Disconnect(why, true, false);
            Time.timeScale = 1f;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            SceneManager.LoadScene(0);
        }

        public void Visit(Member m)
        {
            if (m.World == 0 || Visiting) return;
            _homeSlot = CoopSaves.Active;
            Visiting = true;
            VisitName = m.Name;
            VisitId = m.Id.m_SteamID;
            Push("world", "0");
            Push("state", "visiting " + m.Name);
            M.Notify("Going to " + m.Name + "'s cafe...");
            Travel(new CSteamID(m.World));
        }

        public void JoinFailed() { _joinDeadline = Time.realtimeSinceStartup + 2f; }

        public void ComeBack()
        {
            if (Visiting && !InMenu) ToMenu("going home");
        }

        void GoHome()
        {
            Visiting = false;
            M.Notify("Back to your own cafe...");
            StartCafe(_homeSlot, null, false);
        }

        public void StartCafe(string slot, string newName, bool rich)
        {
            Push("state", "loading");
            if (slot == null && newName == null) M.StartHostFromMenu(false, 0, false);
            else M.StartCoopCafe(slot, newName, rich, false, 0);
        }

        // ---------- the group ----------

        void TickGroup(float now)
        {
            if (Mode != PlayMode.Own) { if (Members.Count > 0) Members.Clear(); return; }

            if (!InGroup)
            {
                if (M.IsHost && WorldLobby.IsValid() && now > _groupRetry)
                {
                    _groupRetry = now + 15f;
                    if (!PlaceNet.I.IsHost) PlaceNet.I.OpenAsHost(CoopSaves.Active, PlaceCount);
                    MakingGroup = true;
                    _crGroup.Set(SteamMatchmaking.CreateLobby(OpenToFriends ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePrivate, 1 + PlaceNet.I.Book.List.Count));
                    MakingGroup = false;
                }
                return;
            }

            if (CoopManager.InGame && !Visiting)
            {
                Push("money", Money().ToString("0", CultureInfo.InvariantCulture));
                Push("day", TimerManager.Instance.day.ToString());
                Push("cafe", PlayerPrefs.GetString("cafename"));
                bool open = M.IsHost && WorldLobby.IsValid();
                Push("world", open ? WorldLobby.m_SteamID.ToString() : "0");
                Push("state", open ? "open" : "loading");
            }
            Push("ver", CafeTogetherPlugin.Version);

            var list = new List<Member>();
            var me = SteamUser.GetSteamID();
            int n = SteamMatchmaking.GetNumLobbyMembers(Group);
            for (int i = 0; i < n; i++)
            {
                var id = SteamMatchmaking.GetLobbyMemberByIndex(Group, i);
                var m = new Member { Id = id, Me = id == me, Name = SteamFriends.GetFriendPersonaName(id) };
                m.Cafe = SteamMatchmaking.GetLobbyMemberData(Group, id, "cafe");
                m.State = SteamMatchmaking.GetLobbyMemberData(Group, id, "state");
                float.TryParse(SteamMatchmaking.GetLobbyMemberData(Group, id, "money"), NumberStyles.Float, CultureInfo.InvariantCulture, out m.Money);
                int.TryParse(SteamMatchmaking.GetLobbyMemberData(Group, id, "day"), out m.Day);
                ulong.TryParse(SteamMatchmaking.GetLobbyMemberData(Group, id, "world"), out m.World);
                list.Add(m);
                // Older versions can't show the cafes on Cafe Street.
                if (!m.Me && m.World != 0 && SteamMatchmaking.GetLobbyMemberData(Group, id, "ver") != CafeTogetherPlugin.Version && _oldTold.Add(id.m_SteamID))
                    M.Notify(m.Name + " has a different version of Cafe Together. Get the same one to see each other's cafes.");
            }
            foreach (var m in list)
                if (!m.Me && Members.Count > 0 && !Members.Any(o => o.Id == m.Id)) M.Notify(m.Name + " joined your group. Press F8 to see everyone.");
            foreach (var o in Members)
                if (!o.Me && !list.Any(m => m.Id == o.Id)) M.Notify(o.Name + " left the group.");
            Members = list.OrderByDescending(m => m.Money).ToList();
        }

        static float Money()
        {
            try { return (float)MoneyGet.Invoke(null, null); }
            catch { return PlayerPrefs.GetFloat("money"); }
        }

        readonly HashSet<ulong> _oldTold = new HashSet<ulong>();
        void Push(string key, string value)
        {
            if (!InGroup) return;
            string old;
            if (_sent.TryGetValue(key, out old) && old == value) return;
            _sent[key] = value;
            SteamMatchmaking.SetLobbyMemberData(Group, key, value ?? "");
        }

        void OnGroupCreated(LobbyCreated_t r, bool fail)
        {
            if (fail || r.m_eResult != EResult.k_EResultOK) { M.Notify("Steam could not make the group. Trying again..."); return; }
            var id = new CSteamID(r.m_ulSteamIDLobby);
            if (Mode != PlayMode.Own || InGroup) { SteamMatchmaking.LeaveLobby(id); return; }
            HostId = SteamUser.GetSteamID();
            SteamMatchmaking.SetLobbyData(id, "ct_mode", "city");
            SteamMatchmaking.SetLobbyData(id, "ct_host", HostId.m_SteamID.ToString());
            EnterGroup(id);
            CafeTogetherPlugin.Log.LogInfo("Group ready.");
            if (AutoInvite) { AutoInvite = false; Screens.I.OpenPanelSoon(); }
        }

        void EnterGroup(CSteamID id)
        {
            Group = id;
            Mode = PlayMode.Own;
            _sent.Clear();
            Members.Clear();
            _nextTick = 0f;
        }

        public void JoinedGroup(CSteamID id)
        {
            ulong host;
            ulong.TryParse(SteamMatchmaking.GetLobbyData(id, "ct_host"), out host);
            HostId = new CSteamID(host);
            PlaceNet.I.Reset();
            EnterGroup(id);
            Visiting = false;
            Push("state", "choosing a place");
            Screens.I.ShowPlaces();
        }

        public void LeaveGroup()
        {
            // Hand the latest state of my place to the host before going.
            if (InGroup && PlaceNet.I.MyFile != null && !Visiting && M.IsHost && CoopManager.InGame) M.SaveWorldNow("leaving the city");
            Visiting = false;
            _joinTarget = 0;
            if (InGroup) SteamMatchmaking.LeaveLobby(Group);
            PlaceNet.I.Reset();
            HostId = CSteamID.Nil;
            Group = CSteamID.Nil;
            Members.Clear();
            Mode = PlayMode.Shared;
        }

        void OnInvite(LobbyInvite_t r)
        {
            if (r.m_ulSteamIDLobby == Group.m_SteamID || r.m_ulSteamIDLobby == WorldLobby.m_SteamID) return;
            InviteLobby = new CSteamID(r.m_ulSteamIDLobby);
            InviteFrom = SteamFriends.GetFriendPersonaName(new CSteamID(r.m_ulSteamIDUser));
            InviteUntil = Time.realtimeSinceStartup + 60f;
        }

        void OnApplicationQuit() { if (InGroup) SteamMatchmaking.LeaveLobby(Group); }
    }

    // All windows: the main menu screens, the F8 panel and the invite pop-up.
    public class Screens : MonoBehaviour
    {
        public static Screens I;
        enum Page { Home, Host, Join, Places }

        class Friend { public CSteamID Id, Lobby; public string Name; public bool Playing; }

        Page _page;
        bool _wasOpen, _panel, _froze, _rich, _useSolo;
        string _slot, _newName = "Our Cafe", _confirm;
        float _confirmUntil, _nextFriends;
        Vector2 _scrollA, _scrollB;
        readonly List<Friend> _friends = new List<Friend>();
        readonly Dictionary<ulong, float> _invited = new Dictionary<ulong, float>();
        PlayerRaycast _ray;
        EventSystem _es;

        Texture2D _shade, _box, _yellow, _btn, _btnHot, _sel, _fieldBg;
        GUIStyle _title, _head, _text, _dim, _button, _big, _card, _cardOn, _field, _center;
        const float W = 1920f;

        static readonly MethodInfo DetectFont = AccessTools.Method(typeof(MainMenu), "DetectGameFont");

        void Awake() { I = this; }

        public bool PanelOpen { get { return _panel; } }
        public void ShowPlaces() { _page = Page.Places; _wasOpen = true; MainMenu.LobbyOpen = true; }
#if TEST
        public void TestPage(string p) { _page = (Page)Enum.Parse(typeof(Page), p); _wasOpen = true; MainMenu.LobbyOpen = true; }
#endif

        // ---------- F8 panel ----------

        public void OpenPanel()
        {
            if (_panel || !CoopManager.InGame) return;
            _panel = true;
            _nextFriends = 0f;
            _froze = false;
            var p = PlayerMotorFunction.Instance;
            if (!PauseOpen() && p != null && !p.freezed)
            {
                p.Freeze();
                _froze = true;
                _ray = FindObjectOfType<PlayerRaycast>();
                if (_ray != null) _ray.enabled = false;
            }
            _es = EventSystem.current;
            if (_es != null) _es.enabled = false;
        }

        // Opens once the game's own welcome window is out of the way.
        bool _soon;
        public void OpenPanelSoon() { _soon = true; }

        bool WelcomeOpen()
        {
            PauseOpen();
            return _tips != null && _tips.welcomeToGameTips != null && _tips.welcomeToGameTips.activeInHierarchy;
        }

        public void ClosePanel(bool giveBackControl)
        {
            if (!_panel) return;
            _panel = false;
            if (_es != null) _es.enabled = true;
            if (_ray != null) _ray.enabled = true;
            _es = null;
            _ray = null;
            if (_froze && giveBackControl && PlayerMotorFunction.Instance != null)
            {
                PlayerMotorFunction.Instance.Defrost();
                if (!PauseOpen()) { Cursor.lockState = CursorLockMode.Locked; Cursor.visible = false; }
            }
            _froze = false;
        }

        GameTipsManager _tips;
        bool PauseOpen()
        {
            if (_tips == null) _tips = FindObjectOfType<GameTipsManager>();
            return _tips != null && _tips.pausePanel != null && _tips.pausePanel.activeInHierarchy;
        }

        void Update()
        {
            if (MainMenu.LobbyOpen && !_wasOpen) _page = Page.Home;
            _wasOpen = MainMenu.LobbyOpen;
            if (!CoopManager.InGame) { ClosePanel(false); _soon = false; }
            else if (_soon && !WelcomeOpen()) { _soon = false; OpenPanel(); }

            if (CoopManager.InGame && Input.GetKeyDown(KeyCode.F8)) { if (_panel) ClosePanel(true); else OpenPanel(); }
            else if (_panel && Input.GetKeyDown(KeyCode.Escape)) ClosePanel(true);

            if (InvitePending())
            {
                if (Input.GetKeyDown(KeyCode.F9)) Session.I.RequestJoin(Session.I.InviteLobby);
                else if (Input.GetKeyDown(KeyCode.F10)) Session.I.InviteLobby = CSteamID.Nil;
            }
            if ((_panel || MainMenu.LobbyOpen) && Time.realtimeSinceStartup > _nextFriends)
            {
                _nextFriends = Time.realtimeSinceStartup + 3f;
                LoadFriends();
            }
        }

        void LateUpdate()
        {
            if (_panel) { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; }
        }

        static bool InvitePending()
        {
            return Session.I.InviteLobby.IsValid() && Time.realtimeSinceStartup < Session.I.InviteUntil;
        }

        void LoadFriends()
        {
            _friends.Clear();
            if (!CoopManager.SteamReady) return;
            int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < n; i++)
            {
                var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                if (SteamFriends.GetFriendPersonaState(id) == EPersonaState.k_EPersonaStateOffline) continue;
                var f = new Friend { Id = id, Name = Short(SteamFriends.GetFriendPersonaName(id), 26), Lobby = CSteamID.Nil };
                FriendGameInfo_t g;
                if (SteamFriends.GetFriendGamePlayed(id, out g) && g.m_gameID.AppID().m_AppId == 1136160) { f.Playing = true; f.Lobby = g.m_steamIDLobby; }
                _friends.Add(f);
            }
            _friends.Sort((a, b) => a.Playing != b.Playing ? (a.Playing ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }

        static string Short(string s, int max)
        {
            s = (s ?? "").Replace("<", "").Replace(">", "");
            return s.Length <= max ? s : s.Substring(0, max - 1) + "…";
        }

        // ---------- drawing ----------

        static Texture2D Tex(float r, float g, float b, float a)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, new Color(r, g, b, a));
            t.Apply();
            return t;
        }

        static GUIStyle St(int size, Color c, TextAnchor a)
        {
            var s = new GUIStyle { font = MainMenu.GameFont, fontSize = size, alignment = a, wordWrap = true, richText = true };
            s.normal.textColor = c;
            return s;
        }

        void Styles()
        {
            if (_title != null && _shade != null) return;
            if (MainMenu.GameFont == null)
                try { DetectFont.Invoke(null, new object[] { FindObjectOfType<MenuManager>() }); } catch { }
            var yellow = new Color(1f, 0.8f, 0.16f);
            var white = new Color(0.94f, 0.94f, 0.94f);
            _shade = Tex(0, 0, 0, 0.72f);
            _box = Tex(0.075f, 0.08f, 0.095f, 0.98f);
            _yellow = Tex(1f, 0.8f, 0.16f, 1f);
            _btn = Tex(0.17f, 0.18f, 0.21f, 1f);
            _btnHot = Tex(0.27f, 0.28f, 0.33f, 1f);
            _sel = Tex(0.29f, 0.24f, 0.08f, 1f);
            _fieldBg = Tex(0.03f, 0.03f, 0.04f, 1f);
            _title = St(52, yellow, TextAnchor.MiddleLeft);
            _head = St(28, yellow, TextAnchor.MiddleLeft);
            _text = St(23, white, TextAnchor.MiddleLeft);
            _dim = St(20, new Color(0.66f, 0.68f, 0.72f), TextAnchor.UpperLeft);
            _center = St(23, white, TextAnchor.MiddleCenter);
            _button = Btn(22, white, _btn, _btnHot);
            _big = Btn(32, new Color(0.1f, 0.09f, 0.05f), _yellow, Tex(1f, 0.88f, 0.42f, 1f));
            _card = Btn(23, white, _btn, _btnHot);
            _card.alignment = TextAnchor.UpperLeft;
            _card.padding = new RectOffset(24, 24, 18, 18);
            _cardOn = new GUIStyle(_card);
            _cardOn.normal.background = _cardOn.hover.background = _cardOn.active.background = _sel;
            _field = St(23, white, TextAnchor.MiddleLeft);
            _field.wordWrap = false;
            _field.padding = new RectOffset(14, 14, 0, 0);
            _field.normal.background = _field.focused.background = _field.hover.background = _fieldBg;
            _field.focused.textColor = _field.hover.textColor = white;
        }

        static GUIStyle Btn(int size, Color c, Texture2D bg, Texture2D hot)
        {
            var s = St(size, c, TextAnchor.MiddleCenter);
            s.normal.background = bg;
            s.hover.background = s.active.background = hot;
            s.hover.textColor = s.active.textColor = c;
            return s;
        }

        static bool B(Rect r, string text, GUIStyle st, bool on)
        {
            bool was = GUI.enabled;
            var c = GUI.color;
            GUI.enabled = was && on;
            if (!on) GUI.color = new Color(1f, 1f, 1f, 0.4f);
            bool hit = GUI.Button(r, text, st);
            GUI.enabled = was;
            GUI.color = c;
            return hit;
        }

        void OnGUI()
        {
            if (Session.M == null) return;
            bool menu = MainMenu.LobbyOpen && Session.InMenu;
            if (!menu && !_panel && !InvitePending()) return;
            Styles();
            GUI.depth = -1001;
            float s = Screen.height / 1080f;
            if (Screen.width / s < 1440f) s = Screen.width / 1440f;
            float vw = Screen.width / s, vh = Screen.height / s;
            GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));

            if (menu || _panel)
            {
                GUI.DrawTexture(new Rect(0, 0, vw, vh), _shade);
                var r = new Rect((vw - 1360f) / 2f, (vh - 860f) / 2f, 1360f, 860f);
                GUI.DrawTexture(r, _box);
                GUI.DrawTexture(new Rect(r.x, r.y, r.width, 5f), _yellow);
                GUI.BeginGroup(r);
                if (menu) DrawMenu(); else DrawPanel();
                if (Time.realtimeSinceStartup < Session.M.LastNoticeUntil)
                    GUI.Label(new Rect(330, 784, 980, 52), "<color=#ffcc29>" + Session.M.LastNotice + "</color>", _text);
                GUI.EndGroup();
            }
            if (InvitePending()) DrawInvite(vw);
        }

        void DrawInvite(float vw)
        {
            var r = new Rect(vw - 520f, 40f, 480f, 170f);
            GUI.DrawTexture(r, _box);
            GUI.DrawTexture(new Rect(r.x, r.y, 5f, r.height), _yellow);
            GUI.Label(new Rect(r.x + 26, r.y + 14, 440, 66), "<color=#ffcc29>" + Short(Session.I.InviteFrom, 24) + "</color> invited you to play", _text);
            if (B(new Rect(r.x + 26, r.y + 94, 210, 54), "JOIN  (F9)", _button, true)) Session.I.RequestJoin(Session.I.InviteLobby);
            if (B(new Rect(r.x + 250, r.y + 94, 204, 54), "NO  (F10)", _button, true)) Session.I.InviteLobby = CSteamID.Nil;
        }

        void DrawMenu()
        {
            string title = _page == Page.Home ? "PLAY TOGETHER" : _page == Page.Host ? "HOST A GAME" : _page == Page.Join ? "JOIN A FRIEND" : "PICK YOUR PLACE";
            GUI.Label(new Rect(50, 30, 1260, 70), title, _title);

            if (Session.M.Online || Session.I.Busy)
            {
                GUI.Label(new Rect(50, 330, 1260, 100), "Connecting...", _center);
                if (B(new Rect(530, 450, 300, 64), "CANCEL", _button, true))
                {
                    Session.I.LeaveGroup();
                    if (Session.M.Online) Session.M.Disconnect("cancelled", true, false);
                }
                return;
            }

            if (!CoopManager.SteamReady)
                GUI.Label(new Rect(50, 300, 1260, 100), "Steam isn't connected. Start the game from Steam.", _center);
            else if (_page == Page.Home) DrawHome();
            else if (_page == Page.Join) DrawJoin();
            else if (_page == Page.Places) DrawPlaces();
            else DrawHost();

            if (B(new Rect(50, 778, 250, 58), _page == Page.Home ? "CLOSE" : "BACK", _button, true))
            {
                if (_page == Page.Places) Session.I.LeaveGroup();
                if (_page == Page.Home) MainMenu.LobbyOpen = false;
                else _page = Page.Home;
            }
        }

        void DrawHome()
        {
            GUI.Label(new Rect(50, 110, 1260, 40), "Everything runs through Steam. No addresses, no other programs.", _dim);
            if (B(new Rect(50, 220, 610, 330), "HOST", _big, true)) _page = Page.Host;
            if (B(new Rect(700, 220, 610, 330), "JOIN A FRIEND", _big, true)) { _page = Page.Join; _nextFriends = 0f; }
            GUI.Label(new Rect(50, 570, 610, 80), "Open a cafe and invite friends.\nShare one cafe, or each run your own.", _dim);
            GUI.Label(new Rect(700, 570, 610, 80), "See which friends are playing and jump in.\nIf they invite you, just press JOIN.", _dim);
        }

        void DrawHost()
        {
            bool own = Session.I.Mode == PlayMode.Own;
            float y = 120;
            {
                if (B(new Rect(50, y, 610, 150), "<size=28><color=#ffcc29>SAME CAFE</color></size>\nEveryone works in one cafe. You share the money, the customers and the work.", own ? _card : _cardOn, true)) Session.I.Mode = PlayMode.Shared;
                if (B(new Rect(700, y, 610, 150), "<size=28><color=#ffcc29>OWN CAFES</color></size>\nOne city, a cafe for everyone. Friends get their own place in your save and can come back to it.", own ? _cardOn : _card, true)) Session.I.Mode = PlayMode.Own;
                y += 175;
            }

            GUI.Label(new Rect(50, y, 610, 40), "SAVED CAFES", _head);
            GUI.Label(new Rect(700, y, 610, 40), "NEW CAFE", _head);
            y += 50;

            var slots = CoopSaves.List(false).Where(q => !System.IO.Path.GetFileName(q.File).StartsWith("place_")).ToList();
            bool solo = PlayerPrefs.GetInt("gamestart") > 5;
            float h = 700 - y;
            int rows = slots.Count + (solo ? 1 : 0);
            if (rows == 0) GUI.Label(new Rect(50, y, 590, 60), "No saved cafes yet. Make a new one.", _dim);
            _scrollA = GUI.BeginScrollView(new Rect(50, y, 610, h), _scrollA, new Rect(0, 0, 585, rows * 66));
            float ry = 0;
            if (solo)
            {
                if (B(new Rect(0, ry, 580, 58), "My single player cafe", _useSolo ? Sel() : _button, true)) { _useSolo = true; _slot = null; UsePlacesOf(null); }
                ry += 66;
            }
            string delete = null;
            foreach (var sl in slots)
            {
                bool on = !_useSolo && _slot == sl.File;
                if (B(new Rect(0, ry, 460, 58), Short(sl.Name, 20) + "   <color=#7dff8a>$" + sl.Money.ToString("N0", CultureInfo.InvariantCulture) + "</color>", on ? Sel() : _button, true)) { _slot = sl.File; _useSolo = false; UsePlacesOf(_slot); }
                bool sure = _confirm == sl.File && Time.realtimeSinceStartup < _confirmUntil;
                if (B(new Rect(468, ry, 112, 58), sure ? "<color=#ff7b7b>SURE?</color>" : "DELETE", _button, true))
                {
                    if (sure) delete = sl.File;
                    else { _confirm = sl.File; _confirmUntil = Time.realtimeSinceStartup + 3f; }
                }
                ry += 66;
            }
            GUI.EndScrollView();
            if (delete != null) { CoopSaves.Delete(delete); if (_slot == delete) _slot = null; }

            _newName = GUI.TextField(new Rect(700, y, 610, 58), _newName, 24, _field);
            if (B(new Rect(700, y + 70, 610, 50), (_rich ? "[X]" : "[  ]") + "  Start with $20,000 instead of $10,000", _button, true)) _rich = !_rich;
            if (B(new Rect(700, y + 132, 610, 66), "CREATE AND START", _big, _newName.Trim().Length > 0)) Go(null, _newName.Trim());

            if (own)
            {
                GUI.Label(new Rect(700, y + 285, 350, 54), "PLACES FOR FRIENDS", _head);
                for (int i = 1; i <= PlaceBook.Max; i++)
                    if (B(new Rect(1060 + (i - 1) * 86, y + 285, 78, 54), i.ToString(), Session.I.PlaceCount == i ? _big : _button, true)) Session.I.PlaceCount = i;
                GUI.Label(new Rect(700, y + 346, 610, 60), "Each friend claims one and it stays theirs. You can add more later. Taken places are never removed.", _dim);
            }
            {
                bool open = Session.I.OpenToFriends;
                if (B(new Rect(700, y + 220, 610, 50), (open ? "[X]" : "[  ]") + "  Friends can join without an invite", _button, true)) Session.I.OpenToFriends = !open;
            }
            bool chosen = _useSolo && solo || _slot != null;
            if (rows > 0 && B(new Rect(50, 706, 610, 58), "START THE SELECTED CAFE", _big, chosen)) Go(_useSolo ? null : _slot, null);
        }

        GUIStyle _selBtn;
        GUIStyle Sel()
        {
            if (_selBtn == null || _selBtn.normal.background == null)
            {
                _selBtn = new GUIStyle(_button);
                _selBtn.normal.background = _selBtn.hover.background = _selBtn.active.background = _sel;
            }
            return _selBtn;
        }

        static void UsePlacesOf(string slot)
        {
            if (PlaceBook.Exists(slot)) Session.I.PlaceCount = Mathf.Max(1, PlaceBook.Open(slot).List.Count);
        }

        void DrawPlaces()
        {
            var net = PlaceNet.I;
            GUI.Label(new Rect(50, 110, 1260, 40), "This is " + Short(SteamFriends.GetFriendPersonaName(Session.I.HostId), 24) + "'s city. Your place is saved here under your name.", _dim);
            if (!net.Known) { GUI.Label(new Rect(50, 330, 1260, 100), "Asking the host for the places...", _center); return; }
            ulong me = SteamUser.GetSteamID().m_SteamID;
            bool mine = net.Places.Any(p => p.Owner == me);
            float y = 165;
            for (int i = 0; i < net.Places.Count; i++)
            {
                var p = net.Places[i];
                bool isMine = p.Owner == me;
                GUI.DrawTexture(new Rect(50, y, 1260, 118), isMine ? _sel : _btn);
                GUI.Label(new Rect(76, y + 14, 850, 44), p.Free ? "FREE PLACE" : string.IsNullOrEmpty(p.Cafe) ? "New cafe" : Short(p.Cafe, 34), _head);
                GUI.Label(new Rect(76, y + 66, 850, 40), p.Free ? "Place " + (i + 1) : (isMine ? "Yours" : Short(p.OwnerName, 24)) + "   <color=#7dff8a>$" + p.Money.ToString("N0", CultureInfo.InvariantCulture) + "</color>   Day " + p.Day, _dim);
                string label = isMine ? "CONTINUE" : p.Free ? "TAKE IT" : "TAKEN";
                bool can = !net.Waiting && (isMine || p.Free && !mine && _newName.Trim().Length > 0);
                if (B(new Rect(1030, y + 27, 254, 64), label, can ? _big : _button, can)) net.Claim(i, _newName.Trim(), _rich);
                y += 130;
            }
            if (!mine)
            {
                GUI.Label(new Rect(50, y + 14, 300, 50), "NAME YOUR CAFE", _head);
                _newName = GUI.TextField(new Rect(360, y + 10, 420, 58), _newName, 24, _field);
                if (B(new Rect(800, y + 10, 510, 58), (_rich ? "[X]" : "[  ]") + "  Start with $20,000", _button, true)) _rich = !_rich;
            }
            if (net.Waiting) GUI.Label(new Rect(50, y + 90, 1260, 40), "Opening your place...", _text);
            else if (net.Problem != "") GUI.Label(new Rect(50, y + 90, 1260, 40), "<color=#ff7b7b>" + net.Problem + "</color>", _text);
        }

        void Go(string slot, string newName)
        {
            Session.I.AutoInvite = _page == Page.Host;
            MainMenu.LobbyOpen = false;
            Session.I.StartCafe(slot, newName, newName != null && _rich);
        }

        void DrawJoin()
        {
            var playing = _friends.Where(f => f.Playing).ToList();
            GUI.Label(new Rect(50, 110, 1260, 40), "Friends playing right now. The list updates by itself.", _dim);
            if (playing.Count == 0)
                GUI.Label(new Rect(50, 300, 1260, 120), "None of your friends are in the game yet.\nWhen one invites you, a pop-up appears here.", _center);
            _scrollA = GUI.BeginScrollView(new Rect(50, 170, 1260, 580), _scrollA, new Rect(0, 0, 1230, playing.Count * 78));
            float y = 0;
            foreach (var f in playing)
            {
                bool open = f.Lobby.IsValid();
                GUI.DrawTexture(new Rect(0, y, 1230, 68), _btn);
                GUI.Label(new Rect(24, y, 800, 68), f.Name + (open ? "   <color=#7dff8a>open</color>" : "   <color=#8a8a8a>playing, not open to join</color>"), _text);
                if (B(new Rect(1010, y + 7, 210, 54), "JOIN", open ? _big : _button, open)) Session.I.RequestJoin(f.Lobby);
                y += 78;
            }
            GUI.EndScrollView();
        }

        void DrawPanel()
        {
            var S = Session.I;
            var M = Session.M;
            GUI.Label(new Rect(50, 30, 800, 70), "FRIENDS", _title);
            GUI.Label(new Rect(700, 110, 610, 40), "INVITE", _head);
            bool own = S.Mode == PlayMode.Own;
            GUI.Label(new Rect(50, 110, 610, 40), own ? "EVERYONE'S CAFES" : "IN THIS CAFE", _head);

            float y = 165;
            if (own)
            {
                foreach (var m in S.Members.ToList())
                {
                    GUI.DrawTexture(new Rect(50, y, 610, 96), m.Me ? _sel : _btn);
                    string cafe = string.IsNullOrEmpty(m.Cafe) ? "" : Short(m.Cafe, 22) + "   ";
                    string line = m.State == "open" || m.Me && !S.Visiting ? "<color=#7dff8a>$" + m.Money.ToString("N0", CultureInfo.InvariantCulture) + "</color>   Day " + m.Day : "<color=#8a8a8a>" + Short(m.State, 26) + "</color>";
                    GUI.Label(new Rect(72, y + 6, 420, 42), Short(m.Name, 22) + (m.Me ? "  (you)" : ""), _text);
                    GUI.Label(new Rect(72, y + 50, 420, 40), cafe + line, _dim);
                    if (!m.Me && B(new Rect(500, y + 21, 144, 54), "VISIT", _big, m.World != 0 && !S.Visiting)) { S.Visit(m); return; }
                    y += 106;
                }
                foreach (var p in PlaceNet.I.Places.Where(q => q.Free || !S.Members.Any(m => m.Id.m_SteamID == q.Owner)).ToList())
                {
                    GUI.DrawTexture(new Rect(50, y, 610, 56), _btn);
                    GUI.Label(new Rect(72, y, 560, 56), p.Free ? "<color=#8a8a8a>Free place</color>" : Short(p.OwnerName, 18) + "   <color=#8a8a8a>" + Short(p.Cafe, 20) + ", away</color>", _text);
                    y += 64;
                }
                if (S.Members.Count == 0) GUI.Label(new Rect(50, y, 610, 60), "Setting up your group...", _dim);
                if (S.Visiting && B(new Rect(50, 640, 610, 66), "BACK TO MY CAFE", _big, true)) { S.ComeBack(); return; }
            }
            else if (M.Online)
            {
                foreach (var p in M.Players.ToList())
                {
                    GUI.DrawTexture(new Rect(50, y, 610, 62), _btn);
                    GUI.Label(new Rect(72, y, 560, 62), Short(p.Value, 26), _text);
                    y += 70;
                }
            }
            else
            {
                GUI.Label(new Rect(50, y, 610, 70), "You're playing alone. Open your cafe to let friends in.", _text);
                if (B(new Rect(50, y + 85, 610, 66), "SHARE THIS CAFE", _big, true)) { S.Mode = PlayMode.Shared; M.HostSteam(); }
                if (B(new Rect(50, y + 165, 610, 66), "OWN CAFES GROUP", _big, true)) { S.PlaceCount = PlaceBook.Max; S.Mode = PlayMode.Own; M.HostSteam(); }
            }

            var target = S.InviteTarget;
            bool can = target.IsValid();
            if (_friends.Count == 0) GUI.Label(new Rect(700, 165, 610, 60), "No friends online on Steam.", _dim);
            _scrollB = GUI.BeginScrollView(new Rect(700, 165, 610, 530), _scrollB, new Rect(0, 0, 585, _friends.Count * 66));
            float fy = 0;
            foreach (var f in _friends)
            {
                float t;
                bool sent = _invited.TryGetValue(f.Id.m_SteamID, out t) && Time.realtimeSinceStartup < t;
                GUI.DrawTexture(new Rect(0, fy, 580, 58), _btn);
                GUI.Label(new Rect(18, fy, 390, 58), f.Name + (f.Playing ? "  <color=#7dff8a>in game</color>" : ""), _text);
                if (B(new Rect(420, fy + 5, 152, 48), sent ? "SENT" : "INVITE", sent ? _button : _big, can && !sent))
                    if (SteamMatchmaking.InviteUserToLobby(target, f.Id)) _invited[f.Id.m_SteamID] = Time.realtimeSinceStartup + 15f;
                fy += 66;
            }
            GUI.EndScrollView();
            if (B(new Rect(700, 706, 610, 52), "OPEN STEAM'S INVITE WINDOW INSTEAD", _button, can)) SteamFriends.ActivateGameOverlayInviteDialog(target);
            if (B(new Rect(50, 778, 250, 58), "CLOSE  (F8)", _button, true)) ClosePanel(true);
        }
    }

    [HarmonyPatch]
    static class Hooks
    {
        // --- our screens instead of the old menu ---
        [HarmonyPatch(typeof(MainMenu), "OnGUI"), HarmonyPrefix]
        static bool OldMenu() { return false; }

        // --- English ---
        [HarmonyPatch(typeof(CoopManager), "Notify"), HarmonyPrefix]
        static void Notify(ref string text) { text = English.Of(text); }

        [HarmonyPatch(typeof(CoopManager), "Status", MethodType.Getter), HarmonyPostfix]
        static void Status(ref string __result) { __result = English.Of(__result); }

        [HarmonyPatch(typeof(PauseMenu), "SetLabel"), HarmonyPrefix]
        static void Label(ref string label)
        {
            var s = Session.I;
            if (label == "OTURUMDAN AYRIL" && s.Visiting) label = "BACK TO MY CAFE";
            else if (label == "OTURUMU KAPAT" && s.Mode == PlayMode.Own) label = "LEAVE GROUP";
            else label = English.Of(label);
        }

        [HarmonyPatch(typeof(PauseMenu), "Refresh"), HarmonyPostfix]
        static void PauseButtons(GameObject ____invite, GameObject ____leave)
        {
            Move(____invite, -220f);
            Move(____leave, -366f);
        }

        static void Move(GameObject go, float y)
        {
            if (go != null) ((RectTransform)go.transform).anchoredPosition = new Vector2(665f, y);
        }

        // --- inviting ---
        [HarmonyPatch(typeof(CoopManager), "InviteFriends"), HarmonyPrefix]
        static bool Invite()
        {
            var s = Session.I;
            // In "own cafes" the panel opens once the group exists.
            if (s.Mode == PlayMode.Own && !s.InGroup) return false;
            if (s.Mode == PlayMode.Own && !s.AutoInvite && !InviteClick) return false;
            s.AutoInvite = false;
            if (InviteClick) Screens.I.OpenPanel(); else Screens.I.OpenPanelSoon();
            return false;
        }

        static bool InviteClick;

        [HarmonyPatch(typeof(PauseMenu), "OnInvite"), HarmonyPrefix]
        static void InvitePressed() { InviteClick = true; if (!Session.M.Online) Session.I.Mode = PlayMode.Shared; }

        [HarmonyPatch(typeof(PauseMenu), "OnInvite"), HarmonyFinalizer]
        static void InvitePressedDone() { InviteClick = false; }

        // --- lobbies ---
        [HarmonyPatch(typeof(SteamMatchmaking), "CreateLobby"), HarmonyPrefix]
        static void LobbyKind(ref ELobbyType eLobbyType)
        {
            var s = Session.I;
            if (s.MakingGroup) return;
            if (s.Mode == PlayMode.Own) eLobbyType = ELobbyType.k_ELobbyTypeInvisible;
            else if (!s.OpenToFriends) eLobbyType = ELobbyType.k_ELobbyTypePrivate;
        }

        [HarmonyPatch(typeof(CoopManager), "OnJoinRequested"), HarmonyPrefix]
        static bool JoinRequested(GameLobbyJoinRequested_t r)
        {
            Session.I.RequestJoin(r.m_steamIDLobby);
            return false;
        }

        [HarmonyPatch(typeof(CoopManager), "OnLobbyEnter"), HarmonyPrefix]
        static bool LobbyEnter(LobbyEnter_t r)
        {
            var id = new CSteamID(r.m_ulSteamIDLobby);
            if (id == Session.I.Group) return false;
            if (r.m_EChatRoomEnterResponse != 1) { Session.I.JoinFailed(); return true; }
            if (SteamMatchmaking.GetLobbyOwner(id) == SteamUser.GetSteamID()) return false;
            if (SteamMatchmaking.GetLobbyData(id, "ct_mode") != "city") return true;
            if (Session.InMenu && !Session.M.Online) Session.I.JoinedGroup(id);
            else SteamMatchmaking.LeaveLobby(id);
            return false;
        }

        // --- places ---
        [HarmonyPatch(typeof(CoopSaves), "NewFile"), HarmonyPostfix]
        static void PlaceFile(ref string __result) { if (PlaceNet.I.CreatingPlace) __result = PlaceNet.I.MyFile; }

        [HarmonyPatch(typeof(CoopSaves), "SaveCurrentTo"), HarmonyPostfix]
        static void PlaceSaved(string file) { PlaceNet.I.Saved(file); }

        // --- leaving ---
        [HarmonyPatch(typeof(PauseMenu), "OnLeave"), HarmonyPrefix]
        static void Leave() { if (!Session.I.Visiting) Session.I.LeaveGroup(); }

        [HarmonyPatch(typeof(GameTipsManager), "YesMenuButton"), HarmonyPrefix]
        static void MainMenuPressed() { Session.I.LeaveGroup(); }
    }

    static class English
    {
        static readonly Dictionary<string, string> Map = new Dictionary<string, string>
        {
            { "Cevrimdisi", "Offline" },
            { "Baglaniliyor... ", "Connecting... " },
            { "Baglaniliyor: ", "Connecting: " },
            { "BAGLI - ", "CONNECTED - " },
            { "Steam lobi (host)", "Steam" },
            { " oyuncu", " players" },
            { "Oyuncu ", "Player " },
            { "Baglanti kapandi: ", "Session ended: " },
            { "Baglanilamadi: ", "Could not connect: " },
            { "Baglanti zaman asimi (", "Connection timed out (" },
            { "Steam hazir degil. Oyunu Steam uzerinden baslat.", "Steam isn't ready. Start the game from Steam." },
            { "Steam hazir degil.", "Steam isn't ready." },
            { "Steam lobisi olusturuluyor...", "Opening your cafe on Steam..." },
            { "Steam lobisi olusturulamadi: ", "Steam could not open the session: " },
            { "Steam lobisi hazir! 'Arkadas Davet Et' ile davet gonder.", "Your cafe is open! Press F8 to invite friends." },
            { "Steam lobisine katiliniyor...", "Joining through Steam..." },
            { "Steam overlay acilamadi: ", "Could not open the Steam window: " },
            { "Bu lobi bir ICS Co-op lobisi degil.", "That isn't a co-op cafe." },
            { "Lobiye girilemedi (kod ", "Could not join, the cafe may be closed or full (code " },
            { "Zaten bir oturumdasin, once ayril.", "You're already in a session. Leave it first." },
            { "Once Steam ile host ol.", "Open your cafe to friends first." },
            { "Host olmak icin once kendi kafende oyuna gir.", "Load your cafe first, then open it to friends." },
            { "Ana menu bulunamadi.", "The main menu wasn't found." },
            { "Kafen yukleniyor, ardindan oturum acilacak...", "Loading your cafe, then opening it to friends..." },
            { "Kafe yuklendi. Co-op aktif!", "You're in! Co-op is on." },
            { "Kendi kafe kaydin geri yuklendi.", "Your own save is back." },
            { "Co-op kafe acilamadi: ", "Could not open that cafe: " },
            { "Host baslatilamadi: ", "Could not host: " },
            { "IP ile host baslatildi, port ", "Hosting on port " },
            { ". Arkadasin senin IP adresinle katilabilir.", "." },
            { "Host'un kafesi indirildi (", "Got the host's cafe (" },
            { " kayit). Yukleniyor...", " entries). Loading..." },
            { "host ile baglanti koptu", "lost connection to the host" },
            { "host reddetti: ", "the host said no: " },
            { "mod surumu farkli (host 1.5.2, sen ", "you have different mod versions (host 1.5.2, you " },
            { "host su an oyunda degil", "the host isn't in their cafe right now" },
            { "oda dolu", "the cafe is full" },
            { "host ana menuye dondu", "the host went to the main menu" },
            { "ana menuye dondun", "you went to the main menu" },
            { "oturumdan ayrildin", "you left" },
            { "oturum kapatildi", "session closed" },
            { "oyun kapatildi", "game closed" },
            { "iptal edildi", "cancelled" },
            { " kafeye katildi", " joined the cafe" },
            { " ayrildi.", " left." },
            { "Uyku istegi host'a gonderildi...", "Asked the host to end the day..." },
            { " uyumaya gitti, yeni gun basliyor", " went to sleep, a new day is starting" },
            { "Bilgisayari su an ", "The computer is being used by " },
            { " kullaniyor.", "." },
            { "Bu kutuyu baska bir oyuncu senden once aldi.", "Another player took that box first." },
            { "Bu esyayi baska bir oyuncu tasiyor.", "Another player is carrying that." },
            { "Elindeki esya baska bir oyuncu tarafindan kaldirildi.", "Another player removed what you were holding." },
            { "Esyalar host ile esitleniyor (", "Syncing items with the host (" },
            { "Asci ise alindi (diger oyuncu).", "Another player hired the chef." },
            { "Koruma ise alindi (diger oyuncu).", "Another player hired the guard." },
            { " siparisi teslim etti (", " delivered an order (" },
            { "ARKADAS DAVET ET", "INVITE FRIENDS" },
            { "OTURUMDAN AYRIL", "LEAVE SESSION" },
            { "OTURUMU KAPAT", "CLOSE SESSION" },
        };

        static readonly KeyValuePair<string, string>[] Ordered = Map.OrderByDescending(k => k.Key.Length).ToArray();

        public static string Of(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string whole;
            if (Map.TryGetValue(s, out whole)) return whole;
            foreach (var k in Ordered) if (s.Contains(k.Key)) s = s.Replace(k.Key, k.Value);
            return s;
        }
    }

}
