using System;
using System.Collections.Generic;
using System.Linq;
using ICSCoop;
using UnityEngine;
using UnityEngine.UI;

namespace CafeTogether
{
    // One cafe on Cafe Street: a full copy of the game's cafe building that shows how a friend's real cafe looks.
    class CafeCopy
    {
        public readonly int Index;
        public readonly GameObject Top;
        public readonly Transform Root;     // Places in the real cafe are local places under this.
        public ulong Shows;
        public Look Look;
        public bool Unlocked;

        readonly Transform _door;
        readonly Quaternion _shut;
        readonly List<Text> _names = new List<Text>();
        readonly GameObject _openText, _closedText;
        readonly Material _wall, _floor, _ceiling;
        readonly GameObject _neon;
        readonly Transform _inner;
        readonly GameObject[] _rooms = new GameObject[7];
        readonly List<GameObject> _trash = new List<GameObject>();
        readonly GameObject _lamps;
        readonly Dictionary<string, List<GameObject>> _things = new Dictionary<string, List<GameObject>>();
        readonly Transform _thingRoot, _peopleRoot;
        float _swing;

        class Person { public GameObject Body; public Animator Anim; public int[] Bools; public Vector3 Pos; public float Yaw, At, Time, Odd = -1f; public int Hash; }
        readonly Dictionary<int, Person> _people = new Dictionary<int, Person>();

        public CafeCopy(int i)
        {
            Index = i;
            Top = new GameObject("CafeTogether_Cafe" + (i + 1));
            Root = Kit.Root("Cafe", Top.transform, Street.Doors[i] - Look.Turn * Look.Door, Look.Turn);
            // What can only be seen from close by.
            _inner = Kit.Root("Inside", Root, Vector3.zero, Quaternion.identity);
            _thingRoot = Kit.Root("Things", _inner, Vector3.zero, Quaternion.identity);
            _peopleRoot = Kit.Root("People", _inner, Vector3.zero, Quaternion.identity);
            var cafe = GameObject.Find("InGameModels").transform.Find("InternetCafe");
            Animator doorAnim = null;
            foreach (Transform part in cafe)
                foreach (Transform t in part)
                {
                    // The owner's desk computer is a whole computer with its cameras. The rest is just furniture.
                    if (t.GetComponentInChildren<Camera>(true) != null || t.GetComponentInChildren<ComputerCameraZoom>(true) != null || t.GetComponentInChildren<Chef>(true) != null || t.name == "ThiefEffectPos" || t.name == "WalkPos") continue;
                    var g = Kit.Copy(t, part.name == "Building" ? Root : _inner);
                    if (part.name != "Building" || t.name == "Floor") foreach (var q in g.GetComponentsInChildren<Renderer>(true)) q.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    if (part.name == "Lamps") { if (_lamps == null) _lamps = new GameObject("Lamps"); _lamps.transform.SetParent(_inner, false); g.transform.SetParent(_lamps.transform, false); foreach (var l in g.GetComponentsInChildren<Light>(true)) l.shadows = LightShadows.None; }
                    if (t.name == "OutDoor") { _door = g.transform; doorAnim = t.GetComponent<Animator>(); }
                    if (t.name == "Sign_Open") _neon = g;
                    if (t.name == "plank") foreach (var x in g.GetComponentsInChildren<Text>(true)) { x.enabled = true; _names.Add(x); }
                }
            if (_door != null)
            {
                _shut = _door.localRotation;
                foreach (var x in _door.GetComponentsInChildren<Text>(true))
                {
                    var n = x.name.ToLowerInvariant();
                    if (n.StartsWith("open")) _openText = x.gameObject; else if (n.StartsWith("clos")) _closedText = x.gameObject;
                }
            }
            _wall = Repaint("wallMaterial"); _floor = Repaint("floorMaterial"); _ceiling = Repaint("ceilingMaterial");

            var locks = Look.Locks();
            for (int k = 0; k < locks.Length; k++)
            {
                var d = locks[k];
                if (d == null || d.dangerCollider == null) continue;
                var room = new GameObject("Closed " + d.name);
                room.transform.SetParent(_inner, false);
                var g = Kit.Copy(d.transform, room.transform);
                g.SetActive(true);
                foreach (Transform c in g.GetComponentsInChildren<Transform>(true)) c.gameObject.SetActive(true);
                if (!d.dangerCollider.transform.IsChildOf(d.transform)) Kit.Copy(d.dangerCollider.transform, room.transform).SetActive(true);
                _rooms[k] = room;
            }
            foreach (var t in Look.Rubbish())
            {
                var g = Kit.Copy(t, _inner);
                foreach (var c in g.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.Destroy(c);
                g.SetActive(false);
                _trash.Add(g);
            }
            Show(0, null, "", false, false);
        }

        // Gives this copy its own paint, so changing it doesn't repaint the player's own cafe.
        Material Repaint(string field)
        {
            var was = Look.PaintOf(field);
            if (was == null) return null;
            var mine = new Material(was);
            foreach (var r in Root.GetComponentsInChildren<Renderer>(true))
            {
                var ms = r.sharedMaterials;
                bool hit = false;
                for (int i = 0; i < ms.Length; i++) if (ms[i] == was) { ms[i] = mine; hit = true; }
                if (hit) r.sharedMaterials = ms;
            }
            return mine;
        }

        static void Set(Material m, string name)
        {
            var t = Look.Picture(name);
            if (m != null && t != null) m.mainTexture = t;
        }

        public void Show(ulong who, Look look, string name, bool open, bool unlocked)
        {
            Unlocked = unlocked;
            foreach (var t in _names) if (t.text != name) t.text = name;
            if (_neon != null && _neon.activeSelf != open) _neon.SetActive(open);
            if (_openText != null) _openText.SetActive(open);
            if (_closedText != null) _closedText.SetActive(!open);
            if (_lamps != null && _lamps.activeSelf != open) _lamps.SetActive(open);
            if (who == Shows && look == Look && Look != null) return;
            if (who != Shows) ClearPeople();
            Shows = who;
            Look = look;
            if (look == null) look = new Look { Rooms = 0 };
            Set(_wall, look.Wall); Set(_floor, look.Floor); Set(_ceiling, look.Ceiling);
            for (int i = 0; i < _rooms.Length; i++) if (_rooms[i] != null) _rooms[i].SetActive((look.Rooms & 1 << i) == 0);
            for (int i = 0; i < _trash.Count; i++)
            {
                bool on = i / 8 < look.Trash.Length && (look.Trash[i / 8] & 1 << (i % 8)) != 0;
                if (_trash[i].activeSelf != on) _trash[i].SetActive(on);
            }
            Things(look);
        }

        // Keeps what is still in its place and only makes what is new.
        void Things(Look look)
        {
            var old = new Dictionary<string, List<GameObject>>(_things);
            _things.Clear();
            foreach (var it in look.Items)
            {
                string key = it.Id + "|" + it.Poster + "|" + it.Pos.ToString("F2") + it.Rot.ToString("F2");
                List<GameObject> l;
                GameObject g = null;
                if (old.TryGetValue(key, out l) && l.Count > 0) { g = l[l.Count - 1]; l.RemoveAt(l.Count - 1); }
                else
                {
                    var prefab = Look.PrefabOf(it.Id);
                    if (prefab == null) continue;
                    var poster = prefab.GetComponent<Poster>();
                    g = Kit.Prefab(prefab, _thingRoot, it.Pos, it.Rot);
                    foreach (var q in g.GetComponentsInChildren<Renderer>(true)) q.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    if (poster != null && it.Poster > 0) Paper(prefab, poster, g, it.Poster);
                }
                if (!_things.TryGetValue(key, out l)) _things[key] = l = new List<GameObject>();
                l.Add(g);
            }
            foreach (var l in old.Values) foreach (var g in l) UnityEngine.Object.Destroy(g);
        }

        static void Paper(GameObject prefab, Poster p, GameObject copy, int number)
        {
            var fi = typeof(Poster).GetField("poster" + number);
            var pic = fi == null ? null : fi.GetValue(p) as Texture;
            if (pic == null || p.frontPoster == null) return;
            int at = Array.IndexOf(prefab.GetComponentsInChildren<Transform>(true), p.frontPoster.transform);
            var all = copy.GetComponentsInChildren<Transform>(true);
            if (at >= 0 && at < all.Length && all[at].GetComponent<Renderer>() != null) all[at].GetComponent<Renderer>().material.mainTexture = pic;
        }

        public Vector3 Out(Vector3 real) { return Root.TransformPoint(real); }
        public Vector3 In(Vector3 here) { return Root.InverseTransformPoint(here); }
        public float YawOut { get { return Root.eulerAngles.y; } }
        public int ThingCount { get { return _things.Values.Sum(l => l.Count); } }
        public int PeopleCount { get { return _people.Count; } }
        public bool DoorOpen { get { return _swing > 0.6f; } }

        // The door opens for anyone who comes close.
        public void Tick(Vector3 me, IEnumerable<Vector3> others)
        {
            if (_door == null || !Top.activeInHierarchy) return;
            bool close = (me - Street.Doors[Index]).sqrMagnitude < 196f || Look.Inside(In(me));
            if (_inner.gameObject.activeSelf != close) _inner.gameObject.SetActive(close);
            if (!close) return;
            var at = Street.Doors[Index];
            bool near = (Unlocked || Look.Inside(In(me))) && ((me - at).sqrMagnitude < 9f || others.Any(o => (o - at).sqrMagnitude < 5f));
            float to = near ? 1f : 0f;
            if (_swing != to)
            {
                _swing = Mathf.MoveTowards(_swing, to, Time.deltaTime * 2.4f);
                _door.localRotation = _shut * Quaternion.Euler(0, Mathf.SmoothStep(0f, 1f, _swing) * SwingBy, 0);
                foreach (var c in _door.GetComponents<Collider>()) c.enabled = _swing < 0.3f;
            }
            MovePeople();
        }
        internal static float SwingBy = -100f;

        // ---------- the customers inside ----------

        public void Customer(int index, Component model, Vector3 pos, float yaw, int hash, float time, int bools)
        {
            if (!_inner.gameObject.activeInHierarchy) return;
            Person p;
            if (!_people.TryGetValue(index, out p) || p.Body == null)
            {
                var g = Kit.Person(model.gameObject, _peopleRoot);
                p = new Person { Body = g, Anim = g.GetComponentInChildren<Animator>(true) };
                g.transform.localPosition = pos;
                g.transform.localRotation = Quaternion.Euler(0, yaw, 0);
                g.SetActive(true);
                if (p.Anim != null)
                {
                    p.Anim.enabled = true; p.Anim.applyRootMotion = false; p.Anim.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
                    p.Bools = p.Anim.parameters.Where(a => a.type == AnimatorControllerParameterType.Bool).Take(30).Select(a => a.nameHash).ToArray();
                    if (hash != 0 && p.Anim.HasState(0, hash)) p.Anim.Play(hash, 0, time % 1f);
                }
                _people[index] = p;
            }
            p.Pos = pos; p.Yaw = yaw; p.Hash = hash; p.Time = time; p.At = Time.realtimeSinceStartup;
            if (p.Anim != null && p.Bools != null) for (int i = 0; i < p.Bools.Length; i++) p.Anim.SetBool(p.Bools[i], (bools & 1 << i) != 0);
        }

        void MovePeople()
        {
            if (_people.Count == 0) return;
            float now = Time.realtimeSinceStartup, k = 1f - Mathf.Exp(-9f * Time.deltaTime);
            foreach (var id in _people.Where(q => q.Value.Body == null || now - q.Value.At > 2f).Select(q => q.Key).ToList())
            {
                if (_people[id].Body != null) UnityEngine.Object.Destroy(_people[id].Body);
                _people.Remove(id);
            }
            foreach (var p in _people.Values)
            {
                var t = p.Body.transform;
                t.localPosition = (t.localPosition - p.Pos).sqrMagnitude > 9f ? p.Pos : Vector3.Lerp(t.localPosition, p.Pos, k);
                t.localRotation = Quaternion.Slerp(t.localRotation, Quaternion.Euler(0, p.Yaw, 0), k);
                if (p.Anim == null || p.Hash == 0 || p.Anim.IsInTransition(0) || p.Anim.GetCurrentAnimatorStateInfo(0).fullPathHash == p.Hash) { p.Odd = -1f; continue; }
                if (p.Odd < 0f) p.Odd = now;
                else if (now - p.Odd > 0.4f) { p.Odd = -1f; if (p.Anim.HasState(0, p.Hash)) p.Anim.CrossFadeInFixedTime(p.Hash, 0.15f, 0, 0f, p.Time % 1f); }
            }
        }

        void ClearPeople()
        {
            foreach (var p in _people.Values) if (p.Body != null) UnityEngine.Object.Destroy(p.Body);
            _people.Clear();
        }

        public void Destroy()
        {
            if (Top != null) UnityEngine.Object.Destroy(Top);
            foreach (var m in new[] { _wall, _floor, _ceiling }) if (m != null) UnityEngine.Object.Destroy(m);
        }
    }
}
