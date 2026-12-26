using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.UI;

namespace CafeTogether
{
    // Copies pieces of the running game's own scene: walls, floors, lamps, the whole cafe.
    // Nothing of the game is stored in this mod, every copy is made from what is already loaded.
    static class Kit
    {
        // Most of the city is baked into big shared meshes. A copy of such a piece draws at its old place,
        // unless it gets a batch root: then it draws relative to that root.
        static readonly PropertyInfo BatchRoot = typeof(Renderer).GetProperty("staticBatchRootTransform", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        static Transform _limbo;
        // Copies are made in here, switched off, so none of the game's scripts ever start on them.
        static Transform Limbo
        {
            get
            {
                if (_limbo == null) { _limbo = new GameObject("CafeTogether_Limbo").transform; _limbo.gameObject.SetActive(false); }
                return _limbo;
            }
        }

        public static Transform Root(string name, Transform parent, Vector3 pos, Quaternion rot)
        {
            var t = new GameObject(name).transform;
            t.SetParent(parent, false);
            t.localPosition = pos;
            t.localRotation = rot;
            return t;
        }

        // A copy that sits under root exactly as the original sits in the world.
        public static GameObject Copy(Transform src, Transform root)
        {
            var g = Object.Instantiate(src.gameObject, Limbo);
            g.name = src.name;
            Strip(g, false);
            var t = g.transform;
            t.localPosition = src.position;
            t.localRotation = src.rotation;
            t.localScale = src.lossyScale;
            Move(g.transform, root);
            t.SetParent(root, false);
            return g;
        }

        public static GameObject Prefab(GameObject prefab, Transform root, Vector3 pos, Quaternion rot)
        {
            var g = Object.Instantiate(prefab, Limbo);
            Strip(g, false);
            g.transform.localPosition = pos;
            g.transform.localRotation = rot;
            g.transform.SetParent(root, false);
            return g;
        }

        // The body of a person, without a mind.
        public static GameObject Person(GameObject src, Transform root)
        {
            var g = Object.Instantiate(src, Limbo);
            g.SetActive(false);
            Strip(g, true);
            foreach (var c in g.GetComponentsInChildren<Canvas>(true)) c.gameObject.SetActive(false);
            g.transform.SetParent(root, false);
            return g;
        }

        // One piece of the city, with the middle of it at a chosen spot, turned by yaw.
        public static Transform Place(Transform src, Transform parent, Vector3 middle, float yaw)
        {
            if (src == null) return null;
            var c = Box(src).center;
            var turn = Quaternion.Euler(0, yaw, 0);
            var root = Root(src.name, parent, middle - turn * c, turn);
            Copy(src, root).SetActive(true);
            return root;
        }

        public static Bounds Box(Transform t)
        {
            var rs = t.GetComponentsInChildren<Renderer>(true).Where(r => !(r is ParticleSystemRenderer)).ToArray();
            if (rs.Length == 0) return new Bounds(t.position, Vector3.zero);
            var b = rs[0].bounds;
            foreach (var r in rs) b.Encapsulate(r.bounds);
            return b;
        }

        // Draws baked pieces relative to root. The engine would merge pieces from different places into one drawing
        // and put them all at the first place, so every root gets a mark that keeps its pieces apart.
        public static void Move(Transform piece, Transform root)
        {
            var mark = new MaterialPropertyBlock();
            if (root != null) mark.SetFloat("_CafeTogetherRoot", root.GetInstanceID());
            foreach (var r in piece.GetComponentsInChildren<Renderer>(true))
            {
                // The game worked out in advance what its walls hide. It knows nothing of the new street behind them.
                r.allowOcclusionWhenDynamic = root == null;
                if (!r.isPartOfStaticBatch) continue;
                BatchRoot.SetValue(r, root, null);
                r.SetPropertyBlock(root == null ? null : mark);
            }
        }

        // Leaves only what can be seen, heard walking on, or bumped into.
        public static void Strip(GameObject g, bool person)
        {
            for (int pass = 0; pass < 4; pass++)
            {
                bool left = false;
                foreach (var m in g.GetComponentsInChildren<MonoBehaviour>(true).Reverse())
                {
                    if (m == null || m is Graphic && !person) continue;
                    if (!person && (m is CanvasScaler || m is Shadow || m is Mask)) continue;
                    Object.DestroyImmediate(m);
                    left |= m != null;
                }
                if (!left) break;
            }
            Kill<Joint>(g);
            Kill<Rigidbody>(g);
            Kill<NavMeshAgent>(g);
            Kill<NavMeshObstacle>(g);
            Kill<AudioSource>(g);
            Kill<AudioListener>(g);
            Kill<Camera>(g);
            foreach (var c in g.GetComponentsInChildren<Component>(true)) if (c != null && c.GetType().Name == "VideoPlayer") Object.DestroyImmediate(c);
            if (!person) Kill<Animator>(g);
            foreach (var c in g.GetComponentsInChildren<Collider>(true)) if (person || c.isTrigger) Object.DestroyImmediate(c);
            // The game acts on tags, and expects its own scripts behind them.
            foreach (var t in g.GetComponentsInChildren<Transform>(true)) t.gameObject.tag = "Untagged";
        }

        static void Kill<T>(GameObject g) where T : Component
        {
            foreach (var c in g.GetComponentsInChildren<T>(true)) if (c != null) Object.DestroyImmediate(c);
        }

        public static Light Lamp(Transform root, Vector3 at, float range, float power)
        {
            var l = Root("light", root, at, Quaternion.identity).gameObject.AddComponent<Light>();
            l.type = LightType.Point;
            l.range = range;
            l.intensity = power;
            l.color = new Color(1f, 0.84f, 0.62f);
            return l;
        }
    }

}
