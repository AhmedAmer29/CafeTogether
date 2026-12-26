using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CafeTogether
{
    // Cafe Street: a new street behind the dead end in the south of the city, built from the city's own pieces.
    // It runs west from the passage (x 64.6). Three cafes stand on its south side.
    static class Street
    {
        // Where the cafe doors are.
        public static readonly Vector3[] Doors = { new Vector3(56f, 0f, 42f), new Vector3(34f, 0f, 42f), new Vector3(12f, 0f, 42f) };
        internal const float West = -6f, East = 64.6f, North = 53.4f;

        static Transform _city;
        static readonly List<GameObject> _hidden = new List<GameObject>();
        static readonly List<Transform> _shifted = new List<Transform>();

        static Transform P(string path)
        {
            var t = _city.Find(path);
            if (t == null) CafeTogetherPlugin.Log.LogWarning("City piece not found: " + path);
            return t;
        }
        static Transform Wall(string n) { return P("MainCityParts/Walls/" + n); }
        static Transform Floor(string n) { return P("MainCityParts/Floors/" + n); }

        // Every separate piece of the city whose middle is in the box.
        static IEnumerable<Transform> Pieces(float x0, float x1, float z0, float z1)
        {
            foreach (Transform group in _city)
            {
                if (group.name == "Cube" || group.name == "Lights" || group.name == "Particles" || group.name == "Distant_Buildings" || group.name.StartsWith("outlaw")) continue;
                var sets = group.name == "MainCityParts" ? group.Cast<Transform>().ToArray() : new[] { group };
                foreach (var set in sets)
                    foreach (Transform t in set)
                    {
                        if (!t.gameObject.activeInHierarchy) continue;
                        var b = Kit.Box(t);
                        if (b.size == Vector3.zero || b.size.x > 8f || b.size.z > 8f) continue;
                        var c = b.center;
                        if (c.x >= x0 && c.x <= x1 && c.z >= z0 && c.z <= z1 && c.y < 12f) yield return t;
                    }
            }
        }

        public static GameObject Build()
        {
            var im = GameObject.Find("InGameModels");
            _city = im == null ? null : im.transform.Find("City");
            var top = new GameObject("CafeTogether_Street");
            if (_city == null) return top;
            var me = top.transform;

            // ---- the passage through the wall at the dead end ----
            foreach (var n in new[] { "MainCityParts/Walls/Wall_A_Brick_4x (41)", "Bench_ConcreteStop/Bench (2)", "Bench_ConcreteStop/Bench (3)", "GarbageStuff/Street_Trashcan (1)", "GarbageStuff/GargabeBag_A (6)", "GarbageStuff/Garbage_Set_B (5)", "Pipes_Airducts/Pipe_Set_B (3)", "Wires_PowerLines/PowerLines_ZigZag_A (7)" })
            {
                var t = P(n);
                if (t == null) continue;
                t.gameObject.SetActive(false);
                _hidden.Add(t.gameObject);
            }

            // ---- ground ----
            var plates = Floor("Floor_Sidewalk_Straight_6x3 (16)");
            var road = Floor("Floor_Street_Straight_6x3 (1)");
            var curb = Floor("Floor_StonePavemet_B_3x (7)");
            for (float x = East - 1.6f; x > West; x -= 6f)
            {
                bool end = x > 60f || x < 0f;
                foreach (float z in new[] { 43.5f, 46.5f, 49.5f, 52.5f })
                    if (end || z < 45f || z > 51f) Kit.Place(plates, me, new Vector3(x, -0.1f, z), 0);
                    else Kit.Place(road, me, new Vector3(x, -0.2f, z), 90);
                if (end) continue;
                for (int k = -1; k <= 1; k += 2)
                {
                    Kit.Place(curb, me, new Vector3(x + k * 1.5f, -0.02f, 45f), 90);
                    Kit.Place(curb, me, new Vector3(x + k * 1.5f, -0.02f, 51f), 90);
                }
            }

            // ---- north side: the shop row from the alley behind it ----
            var row = Pieces(45f, 65.52f, 64.4f, 67f).Where(t => !t.name.StartsWith("Floor_") && !t.name.Contains("CornerOut_1x (4)") && !t.name.Contains("CornerOut_1x (1)")).ToList();
            for (float x = East - 0.4f; x > West; x -= 20f)
            {
                var root = Kit.Root("North", me, new Vector3(x - 65f, 0, North - 65.9f), Quaternion.identity);
                foreach (var t in row) if (Kit.Box(t).center.x + x - 65f > West - 0.5f) Kit.Copy(t, root);
            }
            // Two walls of the alley behind reach a little too far.
            var back = Kit.Root("Back", me, new Vector3(0, 0, 0.5f), Quaternion.identity);
            foreach (var t in Pieces(43f, 44f, 55.5f, 56.5f)) { Kit.Move(t, back); _shifted.Add(t); }

            // ---- south side: a block of houses between the cafes ----
            var block = Pieces(50.4f, 65.4f, 58.4f, 61.35f).Where(t => !(t.name.StartsWith("Floor_") && Kit.Box(t).center.z > 60f) && !t.name.StartsWith("Decal")).ToList();
            var side = Wall("Wall_A_Brick_6x (8)");
            for (int i = 0; i <= Doors.Length; i++)
            {
                float left = i == 0 ? Doors[0].x + 4f : (i < Doors.Length ? Doors[i].x + 4f : West);
                var root = Kit.Root("South", me, new Vector3(left - 50.35f, 0, 41.4f - 60.6f), Quaternion.identity);
                foreach (var t in block) Kit.Copy(t, root);
                foreach (float y in new[] { 5.2f, 8.7f })
                {
                    Kit.Place(side, me, new Vector3(left + 0.05f, y, 38.3f), 0);
                    Kit.Place(side, me, new Vector3(left + 15.05f, y, 38.3f), 180);
                }
            }

            // ---- both ends ----
            foreach (float z in new[] { 44f, 48f, 52f })
                for (int k = 0; k < 3; k++) Kit.Place(Wall("Wall_A_Brick_4x (4" + (k + 1) + ")"), me, new Vector3(West + 0.4f, 1.75f + k * 3.5f, z), 0);
            foreach (float z in new[] { 43.5f, 47.5f, 51.5f })
                for (int k = z > 50f ? 1 : 0; k < 3; k++) Kit.Place(Wall("Wall_A_Brick_4x (4" + (k + 1) + ")"), me, new Vector3(East - 0.15f, 1.75f + k * 3.5f, z), 180);
            Kit.Place(P("Bench_ConcreteStop/Bench (2)"), me, new Vector3(West + 0.9f, 0.4f, 46f), 0);
            Kit.Place(P("Bench_ConcreteStop/Bench (3)"), me, new Vector3(West + 0.9f, 0.4f, 49.5f), 0);
            Kit.Place(P("GarbageStuff/Street_Trashcan (1)"), me, new Vector3(West + 0.9f, 0.5f, 47.8f), 0);

            // ---- street life ----
            for (int i = 0; i < Doors.Length; i++)
            {
                float x = Doors[i].x - 7f;
                Kit.Place(P("Lamps/Lamp_StreetHigh (1)"), me, new Vector3(x, 3.8f, 51.7f), 90);
                Kit.Lamp(me, new Vector3(x, 6.2f, 50.2f), 15f, 1.5f);
                Kit.Lamp(me, Doors[i] + new Vector3(-0.6f, 2.9f, 1.8f), 7f, 1.1f);
                Kit.Place(P("Bench_ConcreteStop/Bench (1)"), me, new Vector3(x + 3.5f, 0.4f, 52.9f), 180);
                Kit.Place(P("Manholes/Street_Manhole_B (1)"), me, new Vector3(x + 5f, -0.08f, 47.5f), 0);
            }
            foreach (Transform t in _city.Find("Trees_Grass"))
                if (t.name == "TreeDead_Anim (1)") foreach (float x in new[] { 60.5f, 42.5f, 20f }) Kit.Place(t, me, new Vector3(x, Kit.Box(t).center.y - t.position.y, 52f), x * 7f);
            Kit.Lamp(me, new Vector3(62.5f, 3f, 51.5f), 9f, 1.3f);
            Kit.Lamp(me, new Vector3(67f, 3.2f, 51.5f), 7f, 1.1f);

            // The sign over the passage, made like the one over the cafe's door.
            var beam = im.transform.Find("InternetCafe/Building/plank");
            var board = Kit.Place(beam, me, new Vector3(East + 0.45f, 3.95f, 51.5f), 90f - beam.eulerAngles.y + BoardTurn);
            if (board != null)
            {
                board.localScale = Vector3.one * 1.9f;
                var c = Kit.Box(beam).center;
                board.localPosition = new Vector3(East + 0.45f, 3.95f, 51.5f) - board.localRotation * (c * 1.9f);
                foreach (var t in board.GetComponentsInChildren<UnityEngine.UI.Text>(true)) { t.text = "Cafe Street"; t.enabled = true; }
            }
            return top;
        }
        internal const float BoardTurn = -90f;

        public static void Close()
        {
            foreach (var g in _hidden) if (g != null) g.SetActive(true);
            foreach (var t in _shifted) if (t != null) Kit.Move(t, null);
            _hidden.Clear();
            _shifted.Clear();
        }
    }
}
