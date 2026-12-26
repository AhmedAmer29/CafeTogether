using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using ICSCoop;
using UnityEngine;

namespace CafeTogether
{
    // How a cafe looks right now: its things, colours, rooms and rubbish. Small enough to send around.
    // All positions are where things stand in the real cafe building.
    public class Look
    {
        public struct Item { public string Id; public Vector3 Pos; public Quaternion Rot; public int Poster; }

        public string Name = "", Wall = "", Floor = "", Ceiling = "";
        public bool Open;
        public int Rooms;                       // One bit per locked room that was bought.
        public byte[] Trash = new byte[0];      // One bit per piece of rubbish.
        public List<Item> Items = new List<Item>();

        const int MaxItems = 1500, MaxBytes = 400 * 1024;
        static readonly string[] RoomFields = { "firstLock", "secondLock", "thirdLock", "fourthLock", "fivethLock", "sixLock", "kitchenLock" };
        static readonly string[] RoomKeys = { "buyfirstlock", "buysecondlock", "buythirdlock", "buyfourthlock", "buyfivethlock", "buysixthlock", "buykitchen" };

        // ---- the cafe building ----

        // The building stands at an angle. Seen from the door: x to the side (kitchen side is positive), z below 0 is inside.
        internal static readonly Vector3 Door = new Vector3(53.7f, -3f, 117.2f);
        internal static readonly Quaternion Turn = Quaternion.Euler(0, 180f + 15.4f, 0);
        internal static Vector3 Local(Vector3 world) { return Turn * (world - Door); }
        internal static bool Inside(Vector3 world)
        {
            var p = Local(world);
            if (p.z > -0.1f || p.z < -46f || p.y < -1.5f || p.y > 6f) return false;
            return p.z > -28f ? p.x > -5.4f && p.x < (p.z > -13f ? 11.8f : 5.4f) : p.x > -13.6f && p.x < 4f;
        }

        // ---- reading it from the running game ----

        public static Look Capture()
        {
            var l = new Look { Name = PlayerPrefs.GetString("cafename") };
            var sign = UnityEngine.Object.FindObjectOfType<DoorSign>();
            l.Open = sign != null && sign.cafeIsOpen;
            var paint = Paint();
            if (paint != null)
            {
                l.Wall = NameOf(paint, "wallMaterial");
                l.Floor = NameOf(paint, "floorMaterial");
                l.Ceiling = NameOf(paint, "ceilingMaterial");
            }
            var rooms = Locks();
            for (int i = 0; i < rooms.Length; i++) if (rooms[i] != null && rooms[i].lockOpen) l.Rooms |= 1 << i;
            var trash = Rubbish();
            l.Trash = new byte[(trash.Count + 7) / 8];
            for (int i = 0; i < trash.Count; i++) if (trash[i].gameObject.activeInHierarchy) l.Trash[i / 8] |= (byte)(1 << (i % 8));
            var im = ItemSaverManager.Instance;
            if (im != null && im.itemSavers != null)
                foreach (var s in im.itemSavers)
                {
                    if (s == null || !s.itemSaved || s.item == null || l.Items.Count >= MaxItems || !Inside(s.item.position)) continue;
                    var p = s.item.GetComponent<Poster>();
                    l.Items.Add(new Item { Id = s._itemID ?? "", Pos = s.item.position, Rot = s.item.rotation, Poster = p == null ? 0 : p.posterNumber });
                }
            return l;
        }

        // The same from a save file, for a friend who is not playing right now.
        internal static Look FromSave(byte[] save)
        {
            var l = new Look();
            var f = new Dictionary<string, float>(); var n = new Dictionary<string, int>(); var s = new Dictionary<string, string>();
            foreach (var e in SaveTransfer.Deserialize(save))
            {
                if (e.Key == null) continue;
                f[e.Key] = e.F; n[e.Key] = e.I; s[e.Key] = e.S ?? "";
            }
            Func<string, float> F = k => { float v; return f.TryGetValue(k, out v) ? v : 0f; };
            Func<string, int> N = k => { int v; return n.TryGetValue(k, out v) ? v : 0; };
            Func<string, string> S = k => { string v; return s.TryGetValue(k, out v) ? v : ""; };
            l.Name = S("cafename"); l.Wall = S("wallsaved"); l.Floor = S("floorsaved"); l.Ceiling = S("ceilingsaved");
            for (int i = 0; i < RoomKeys.Length; i++) if (N(RoomKeys[i]) > 0) l.Rooms |= 1 << i;
            foreach (var k in s.Keys.Where(k => k.EndsWith("itemid")).ToArray())
            {
                string b = k.Substring(0, k.Length - 6);
                if (N(b + "bool") <= 5 || l.Items.Count >= MaxItems) continue;
                var p = new Vector3(F(b + "posX"), F(b + "posY"), F(b + "posZ"));
                if (Inside(p)) l.Items.Add(new Item { Id = s[k], Pos = p, Rot = Quaternion.Euler(F(b + "rotX"), F(b + "rotY"), F(b + "rotZ")), Poster = N(b + "poster") });
            }
            return l;
        }

        // Searching the whole game is slow, so what was found is kept.
        static WallColorsPanel _paint;
        static icstore _shop;
        static WallColorsPanel Paint() { return _paint != null ? _paint : _paint = Resources.FindObjectsOfTypeAll<WallColorsPanel>().FirstOrDefault(p => p.gameObject.scene.IsValid()); }
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static Material PaintOf(string field)
        {
            var p = Paint(); var fi = typeof(WallColorsPanel).GetField(field, Any);
            return p == null || fi == null ? null : fi.GetValue(p) as Material;
        }
        static string NameOf(WallColorsPanel p, string field)
        {
            var m = PaintOf(field);
            return m == null || m.mainTexture == null ? "" : m.mainTexture.name;
        }
        // Wall colours by the picture's name or by the game's own name for it.
        internal static Texture Picture(string name)
        {
            var p = Paint();
            if (p == null || string.IsNullOrEmpty(name)) return null;
            foreach (var fi in typeof(WallColorsPanel).GetFields(Any))
            {
                if (!typeof(Texture).IsAssignableFrom(fi.FieldType)) continue;
                var t = fi.GetValue(p) as Texture;
                if (t != null && (t.name == name || string.Equals(fi.Name, name, StringComparison.OrdinalIgnoreCase))) return t;
            }
            return null;
        }
        // The barriers in front of rooms that are not bought yet.
        internal static DangerLock[] Locks()
        {
            var shop = _shop != null ? _shop : _shop = Resources.FindObjectsOfTypeAll<icstore>().FirstOrDefault(p => p.gameObject.scene.IsValid());
            return RoomFields.Select(f => shop == null ? null : typeof(icstore).GetField(f, Any).GetValue(shop) as DangerLock).ToArray();
        }
        internal static List<Transform> Rubbish()
        {
            var l = new List<Transform>();
            var t = UnityEngine.Object.FindObjectOfType<TrashSystem>();
            if (t != null) foreach (Transform room in t.transform) foreach (Transform piece in room) l.Add(piece);
            return l;
        }

        // ---- sending ----

        public byte[] Pack()
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(new DeflateStream(ms, CompressionMode.Compress), Encoding.UTF8))
            {
                w.Write((byte)1); w.Write(Name ?? ""); w.Write(Wall ?? ""); w.Write(Floor ?? ""); w.Write(Ceiling ?? ""); w.Write(Open); w.Write(Rooms);
                w.Write(Trash.Length); w.Write(Trash);
                var ids = Items.Select(i => i.Id).Distinct().ToList();
                w.Write(ids.Count); foreach (var i in ids) w.Write(i);
                w.Write(Items.Count);
                foreach (var i in Items)
                {
                    w.Write((ushort)ids.IndexOf(i.Id));
                    w.Write(Round(i.Pos.x)); w.Write(Round(i.Pos.y)); w.Write(Round(i.Pos.z));
                    w.Write(Round(i.Rot.x)); w.Write(Round(i.Rot.y)); w.Write(Round(i.Rot.z)); w.Write(Round(i.Rot.w));
                    w.Write((byte)Mathf.Clamp(i.Poster, 0, 255));
                }
            }
            return ms.ToArray();
        }
        static float Round(float v) { return Mathf.Round(v * 1000f) / 1000f; }

        // Comes from other players, so nothing in it is trusted. Returns null if it makes no sense.
        public static Look Unpack(byte[] data)
        {
            try
            {
                var all = new MemoryStream();
                using (var d = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
                {
                    var buf = new byte[8192]; int n;
                    while ((n = d.Read(buf, 0, buf.Length)) > 0) { all.Write(buf, 0, n); if (all.Length > MaxBytes) return null; }
                }
                all.Position = 0;
                var r = new BinaryReader(all, Encoding.UTF8);
                if (r.ReadByte() != 1) return null;
                var l = new Look { Name = r.ReadString(), Wall = r.ReadString(), Floor = r.ReadString(), Ceiling = r.ReadString(), Open = r.ReadBoolean(), Rooms = r.ReadInt32() };
                if (l.Name.Length > 40) l.Name = l.Name.Substring(0, 40);
                int trash = r.ReadInt32(); if (trash < 0 || trash > 1000) return null;
                l.Trash = r.ReadBytes(trash);
                int c = r.ReadInt32(); if (c < 0 || c > 500) return null;
                var ids = new string[c]; for (int i = 0; i < c; i++) ids[i] = r.ReadString();
                int m = r.ReadInt32(); if (m < 0 || m > MaxItems) return null;
                for (int i = 0; i < m; i++)
                {
                    int id = r.ReadUInt16(); if (id >= c) return null;
                    var it = new Item { Id = ids[id], Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), Rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), Poster = r.ReadByte() };
                    float q = it.Rot.x * it.Rot.x + it.Rot.y * it.Rot.y + it.Rot.z * it.Rot.z + it.Rot.w * it.Rot.w;
                    if (!(q > 0.5f && q < 1.5f) || !Inside(it.Pos)) continue;
                    l.Items.Add(it);
                }
                return l;
            }
            catch (Exception) { return null; }
        }

        // ---- things ----

        static readonly Dictionary<string, string> Other = new Dictionary<string, string>
        {
            { "waterbootle", "foodBottleWater" }, { "cola", "foodCola" }, { "hotdog", "foodHotDog" }, { "hamburger", "foodHamburger" },
            { "energy", "foodEnergy" }, { "chocolate", "foodChocolate" }, { "tvtable", "tvTable" }, { "miner", "btcMiner" }
        };
        internal static GameObject PrefabOf(string id)
        {
            string field;
            if (!Other.TryGetValue(id, out field)) field = id;
            var fi = typeof(ItemMove).GetField(field, Any);
            return fi == null || fi.FieldType != typeof(GameObject) || ItemMove.Instance == null ? null : fi.GetValue(ItemMove.Instance) as GameObject;
        }
    }
}
