using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// What a customer looks like on one machine: a look prefab (or a plain capsule) eased toward where
/// the host says the customer is. No colliders, no physics, no networking of its own; the
/// CustomerManager moves it. If the look has an Animator with a float "Speed" parameter, it's set
/// to the customer's walking speed (m/s).
/// </summary>
public class CustomerView : MonoBehaviour
{
    private static readonly int SpeedId = Animator.StringToHash("Speed");

    public ushort Id { get; private set; }

    private Vector3 target;
    private float targetYaw;
    private Animator animator;
    private bool hasSpeed;
    private float shownSpeed;
    private float lift; // the plain capsule's pivot is its middle; a look prefab's is its feet

    public static CustomerView Create(ushort id, GameObject look, Vector3 position, float yaw, Transform parent,
                                      float scale = 1f)
    {
        GameObject go;
        float lift = 0f;
        if (look != null)
        {
            go = Instantiate(look, position, Quaternion.Euler(0f, yaw, 0f), parent);
            SkinCover.RememberRest(go); // (before it animates: where its meshes sit on it, for hiding the skin under clothes)
            if (!Mathf.Approximately(scale, 1f)) go.transform.localScale *= scale; // a child
        }
        else
        {
            lift = 0.9f * scale;
            go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.transform.SetParent(parent, false);
            go.transform.localScale = new Vector3(0.6f, 0.9f, 0.6f) * scale;
            go.transform.SetPositionAndRotation(position + Vector3.up * lift, Quaternion.Euler(0f, yaw, 0f));
            var r = go.GetComponent<Renderer>();
            PlainLook.Apply(r, Color.HSVToRGB((id * 0.137f) % 1f, 0.45f, 0.85f)); // (a primitive's own material is pink in builds)
        }
        go.name = $"Customer {id}";
        foreach (var c in go.GetComponentsInChildren<Collider>(true)) Destroy(c); // never in anyone's way
        foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true)) Destroy(rb);

        var view = go.AddComponent<CustomerView>();
        view.Id = id;
        view.plain = look == null;
        view.lift = lift;
        view.target = position;
        view.targetYaw = yaw;
        view.shown = position + Vector3.up * lift;
        view.animator = go.GetComponentInChildren<Animator>();
        // (Hands on a stroller's handle: added only to those given one, in SetPush.)
        if (view.animator != null)
        {
            view.animator.cullingMode = AnimatorCullingMode.CullCompletely;
            view.animator.applyRootMotion = false; // the manager moves them, not the clips
            foreach (var p in view.animator.parameters)
                if (p.nameHash == SpeedId && p.type == AnimatorControllerParameterType.Float) view.hasSpeed = true;
        }
        SetLayer(go);
        return view;
    }

    private static int customersLayer = -2;

    /// <summary>Everything a customer is made of goes on the "Customers" layer (if it's set up).</summary>
    public static void SetLayer(GameObject go)
    {
        if (customersLayer == -2) customersLayer = LayerMask.NameToLayer("Customers");
        if (customersLayer < 0 || go == null) return;
        foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = customersLayer;
    }

    // The bubble over their head (made the first time it's needed).
    private Transform bubble;
    private TMPro.TextMeshPro bubbleText;
    private SpriteRenderer bubbleIcon;
    private float bubbleUntil, bubbleFor;
    private Color bubbleColor;

    /// <summary>Show a reaction over their head for a few seconds (an icon if given, else the text).</summary>
    public void ShowReaction(string text, Color color, Sprite icon, float seconds)
    {
        if (bubble == null)
        {
            bubble = new GameObject("Reaction", typeof(RectTransform)).transform; // TextMeshPro needs a RectTransform; adding it to a plain Transform swaps (destroys) the cached one
            bubble.SetParent(transform, false);
            bubble.localPosition = Vector3.up * (2.15f - lift);
            bubbleText = bubble.gameObject.AddComponent<TMPro.TextMeshPro>();
            bubbleText.alignment = TMPro.TextAlignmentOptions.Center;
            bubbleText.fontSize = 2.2f;
            bubbleText.outlineWidth = 0.2f;
            bubbleText.rectTransform.sizeDelta = new Vector2(4f, 1f);
            var iconGo = new GameObject("Icon");
            iconGo.transform.SetParent(bubble, false);
            bubbleIcon = iconGo.AddComponent<SpriteRenderer>();
            iconGo.transform.localScale = Vector3.one * 0.5f;
        }
        bubble.gameObject.SetActive(true);
        bubbleText.text = icon == null ? text ?? "" : "";
        bubbleIcon.sprite = icon;
        bubbleColor = color;
        bubbleFor = Mathf.Max(0.1f, seconds);
        bubbleUntil = Time.time + bubbleFor;
    }

    private void UpdateBubble()
    {
        if (bubble == null || !bubble.gameObject.activeSelf) return;
        float left = bubbleUntil - Time.time;
        if (left <= 0f) { bubble.gameObject.SetActive(false); return; }
        var cam = Camera.main;
        if (cam != null) bubble.rotation = Quaternion.LookRotation(bubble.position - cam.transform.position); // face the camera
        float rise = 1f - left / bubbleFor;
        bubble.localPosition = Vector3.up * (2.15f - lift + rise * 0.3f);
        var c = bubbleColor;
        c.a = Mathf.Clamp01(left / 0.5f); // fade out at the end
        bubbleText.color = c;
        bubbleIcon.color = new Color(1f, 1f, 1f, c.a);
    }

    /// <summary>Where their feet are shown.</summary>
    public Vector3 Feet => transform.position - Vector3.up * lift;
    /// <summary>A child (set when made).</summary>
    public bool IsChild { get; set; }

    private readonly System.Collections.Generic.List<GameObject> bags = new();
    private GameObject carried;

    /// <summary>
    /// Something held in front of them in both hands (the delivery guy's package): at a child called
    /// "CarryAnchor" if the look has one, else at chest height in front. Null: nothing.
    /// </summary>
    public void SetCarry(GameObject model)
    {
        if (carried != null) Destroy(carried);
        carried = model;
        if (model == null) return;
        SetLayer(model);
        foreach (var c in model.GetComponentsInChildren<Collider>(true)) Destroy(c);
        var t = model.transform;
        Transform anchor = FindChild(transform, "CarryAnchor");
        if (anchor != null) { Attach.To(t, anchor, Vector3.zero, t.localRotation, transform); return; }
        var me = transform;
        Vector3 feet = me.position - Vector3.up * lift;
        t.SetPositionAndRotation(feet + Vector3.up * 1.0f + me.forward * 0.4f, me.rotation * t.rotation);
        t.SetParent(me, true);
    }

    private GameObject pushed;
    private Transform pushHandle, pushLeft, pushRight;
    private static readonly System.Collections.Generic.HashSet<string> warnedNoHandle = new();

    /// <summary>How far apart a customer's hands hold a stroller's Handle (meters; set by CustomerMallLife).</summary>
    public static float StrollerGripSpread = 0.35f;

    /// <summary>How much customers' hands turn to the stroller's grips (0: only placed; set by CustomerMallLife).</summary>
    public static float StrollerTurnHands;

    /// <summary>Where the hands go on the stroller being pushed (null: none, or no Handle on it).</summary>
    public HandsOnHandle.Grip? StrollerGrips()
    {
        if (pushed == null) return null;
        if (pushHandle == null && (pushLeft == null || pushRight == null)) return null;
        var g = pushHandle != null ? HandsOnHandle.Grip.Around(pushHandle, StrollerGripSpread)
                                   : new HandsOnHandle.Grip { forward = transform.forward, up = Vector3.up };
        if (pushLeft != null) g.left = pushLeft.position;
        if (pushRight != null) g.right = pushRight.position;
        g.turn = StrollerTurnHands;
        Quaternion bar = pushHandle != null ? pushHandle.rotation : transform.rotation;
        g.leftTurn = pushLeft != null ? pushLeft.rotation : bar;
        g.rightTurn = pushRight != null ? pushRight.rotation : bar;
        return g;
    }
    private bool plain; // a stand-in capsule (no look): keeps its own color

    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color");

    /// <summary>
    /// Colors: meshes called "Shirt" and "Pants" (when clothes), and the skin ones (named in Skin Parts, or every
    /// other mesh of the look when it's empty) tinted the skin tone. Tints the material's base color, so those
    /// materials want a white or light base color. Meshes starting "Shoe" get the shoe color.
    /// </summary>
    public void SetOutfit(Color skin, bool clothes, Color shirt, Color pants, Color shoes, string[] skinParts,
                          ClothingSet set = null, uint pick = 0, bool noDresses = false, Color? hairColor = null, bool female = false)
    {
        if (plain) return;
        var renderers = GetComponentsInChildren<Renderer>(true);
        if (set != null && set.garments.Count > 0 && DressFrom(set, pick, renderers, skin, clothes, shirt, pants, shoes, noDresses, hairColor, female)) return;
        // Skin: the meshes named in Skin Parts; none named, ones called Body, Head or Skin; none of those either,
        // every mesh but the clothes.
        bool named = skinParts != null && skinParts.Length > 0;
        bool guessed = false;
        if (!named)
            foreach (var r in renderers) if (LooksLikeSkin(r.gameObject.name)) { guessed = true; break; }
        foreach (var r in renderers)
        {
            if (r is not SkinnedMeshRenderer && r is not MeshRenderer) continue;
            string n = r.gameObject.name;
            if (n == "Shirt" || n == "Pants")
            {
                if (clothes) Tint(r, n == "Shirt" ? shirt : pants);
                continue;
            }
            if (n.StartsWith("Shoe")) // Shoes, Shoe_L, Shoe_R...
            {
                Tint(r, shoes);
                continue;
            }
            bool isSkin;
            if (named)
            {
                isSkin = false;
                foreach (var part in skinParts) if (!string.IsNullOrEmpty(part) && n == part) { isSkin = true; break; }
            }
            else isSkin = !guessed || LooksLikeSkin(n);
            if (isSkin) Tint(r, skin);
        }
    }

    // The look's clothing from the Clothing Set: one piece per slot (of the ones this look has, by Customer
    // Weight), the rest off; colored by personality; the skin under it hidden (BodySkin). False: the look has
    // none of the set's meshes (dressed the old way).
    /// <summary>
    /// Which pieces of a set a customer wears (by piece number), from their pick (from their id: the same on every
    /// machine). Have: the pieces on their model. One per slot by Customer Weight (hats by Customer Hat Chance); a
    /// dress takes over the slots it covers.
    /// </summary>
    public static System.Collections.Generic.HashSet<int> PickWorn(ClothingSet set, uint pick, System.Collections.Generic.IEnumerable<int> have,
                                                                   bool noDresses = false, bool female = false)
    {
        var keys = new System.Collections.Generic.List<int>(have);
        // No dresses (children): pieces that take over other slots, or are called a dress, aren't picked.
        if (noDresses) keys.RemoveAll(g => IsDress(set.garments[g]));
        // Hats' versions with hair are only worn in place of their plain hat (below), never picked as hats.
        var pickable = new System.Collections.Generic.List<int>(keys);
        pickable.RemoveAll(g => PlayerBody.IsHairVersion(set.garments, g));
        var worn = new System.Collections.Generic.HashSet<int>();
        int slots = System.Enum.GetValues(typeof(PlayerBody.Slot)).Length;
        for (int slot = 0; slot < slots; slot++)
        {
            uint h = unchecked(pick * (uint)(slot * 2 + 1) + 0x9E3779B9u * (uint)slot);
            h ^= h >> 15;
            if ((PlayerBody.Slot)slot == PlayerBody.Slot.Hat && (h % 1000u) / 1000f >= set.customerHatChance) continue;
            float total = 0f;
            foreach (var g in pickable)
                if ((int)set.garments[g].slot == slot) total += Mathf.Max(0f, set.garments[g].customerWeight);
            if (total <= 0f) continue;
            // Hair: Bald is one more choice, with its own weight (nothing worn).
            if ((PlayerBody.Slot)slot == PlayerBody.Slot.Hair) total += Mathf.Max(0f, female ? set.femaleBaldWeight : set.customerBaldWeight);
            float roll = ((h >> 10) % 10000u) / 10000f * total;
            foreach (var g in pickable)
            {
                var piece = set.garments[g];
                if ((int)piece.slot != slot || piece.customerWeight <= 0f) continue;
                roll -= piece.customerWeight;
                if (roll > 0f) continue;
                worn.Add(g);
                break;
            }
        }
        // A dress takes over its slots (Bottom, maybe Shoes): what was picked for them comes off.
        foreach (int g in new System.Collections.Generic.List<int>(worn))
            if (set.garments[g].takesSlots != null && set.garments[g].takesSlots.Length > 0)
                worn.RemoveWhere(o => o != g && set.garments[g].Takes(set.garments[o].slot));
        // A hat over hair: the hairstyle stays, the hat as its version for over hair (if their model has it). A
        // hairstyle that doesn't fit under hats, or a hat that hides hair: the hairstyle off, the plain hat on.
        int hat = -1, hair = -1;
        foreach (int g in worn)
        {
            if (set.garments[g].slot == PlayerBody.Slot.Hat) hat = g;
            if (set.garments[g].slot == PlayerBody.Slot.Hair) hair = g;
        }
        if (hat >= 0 && hair >= 0)
        {
            if (set.garments[hat].hidesHair || set.garments[hair].hatsTakeItOff) worn.Remove(hair);
            else
            {
                int overHair = PlayerBody.HairVersionOf(set.garments, hat);
                if (overHair >= 0 && keys.Contains(overHair)) { worn.Remove(hat); worn.Add(overHair); }
            }
        }
        return worn;
    }

    private static bool IsDress(PlayerBody.Piece piece) =>
        (piece.takesSlots != null && piece.takesSlots.Length > 0) ||
        (piece.mesh != null && piece.mesh.IndexOf("Dress", System.StringComparison.OrdinalIgnoreCase) >= 0);

    /// <summary>The pieces of a set on a model (piece numbers), in the model's order, as DressFrom sees them.</summary>
    public static System.Collections.Generic.List<int> PiecesOn(ClothingSet set, GameObject model)
    {
        var list = new System.Collections.Generic.List<int>();
        if (set == null || model == null) return list;
        foreach (var r in model.GetComponentsInChildren<Renderer>(true))
        {
            int g = set.IndexOfMesh(r.gameObject.name, out _);
            if (g >= 0 && !list.Contains(g)) list.Add(g);
        }
        return list;
    }

    private bool DressFrom(ClothingSet set, uint pick, Renderer[] renderers, Color skin, bool clothes, Color shirt, Color pants, Color shoes,
                           bool noDresses = false, Color? hairColor = null, bool female = false)
    {
        var have = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<(Renderer r, PlayerBody.MeshRole role)>>();
        foreach (var r in renderers)
        {
            int g = set.IndexOfMesh(r.gameObject.name, out var role);
            if (g < 0) continue;
            if (!have.TryGetValue(g, out var list)) have[g] = list = new System.Collections.Generic.List<(Renderer, PlayerBody.MeshRole)>();
            list.Add((r, role));
        }
        if (have.Count == 0) return false;
        // Clothing on the model that this set doesn't list (another personality's pieces): off too, or they'd
        // be worn on top of what was picked.
        var others = new System.Collections.Generic.List<GameObject>();
        foreach (var r in renderers)
            if (set.IndexOfMesh(r.gameObject.name) < 0 && IsAnyClothing(r.gameObject.name)) others.Add(r.gameObject);

        var worn = PickWorn(set, pick, have.Keys, noDresses, female);
        BodyPart covered = BodyPart.None; // (for an older look's skin parts)
        foreach (int g in worn) covered |= set.garments[g].covers;
        var wornRenderers = new System.Collections.Generic.List<Renderer>();
        var inside = new System.Collections.Generic.HashSet<Renderer>();
        var unused = new System.Collections.Generic.List<GameObject>();
        foreach (var kv in have)
        {
            bool on = worn.Contains(kv.Key);
            var piece = set.garments[kv.Key];
            foreach (var (r, role) in kv.Value)
            {
                r.gameObject.SetActive(on);
                if (!on) { unused.Add(r.gameObject); continue; }
                wornRenderers.Add(r);
                if (piece.coversInside) inside.Add(r);
                if (role == PlayerBody.MeshRole.Extra) continue; // (extras keep their own material)
                // Hair: their hair color, every material on it (or as modeled, with no color picked).
                if (piece.slot == PlayerBody.Slot.Hair)
                {
                    if (hairColor is Color hc) { int n = Mathf.Max(1, r.sharedMaterials.Length); for (int i = 0; i < n; i++) Tint(r, hc, i); }
                    continue;
                }
                Color main;
                if (piece.slot == PlayerBody.Slot.Shoes) main = shoes;
                else if (clothes) main = piece.slot == PlayerBody.Slot.Bottom ? pants : shirt;
                else continue;
                var mats = r.sharedMaterials;
                if (role == PlayerBody.MeshRole.Main && mats.Length > 1)
                {
                    // One mesh, several materials: the cloth and trim colored, the rest (buttons...) as on the model.
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var slotRole = PlayerBody.SlotRole(piece, role, mats, i, r.gameObject.name);
                        if (slotRole == PlayerBody.MeshRole.Main) Tint(r, main, i);
                        else if (slotRole == PlayerBody.MeshRole.Trim && piece.trim != PlayerBody.TrimStyle.OwnColor) Tint(r, PlayerBody.TrimColor(piece, main), i);
                    }
                }
                else if (role == PlayerBody.MeshRole.Main) Tint(r, main);
                else if (piece.trim != PlayerBody.TrimStyle.OwnColor) Tint(r, PlayerBody.TrimColor(piece, main));
            }
        }

        // Shoes not in the set ("Shoes", "Shoe_L"...): the shoe color, as before.
        foreach (var r in renderers)
            if (set.IndexOfMesh(r.gameObject.name) < 0 && r.gameObject.name.StartsWith("Shoe")) Tint(r, shoes);

        // The pieces not worn: gone (a model with every piece of clothing would carry them all for nothing).
        foreach (var go in others) { go.SetActive(false); unused.Add(go); }
        foreach (var go in unused) if (go != null) Destroy(go);

        // Skin: one whole Body mesh (a male / female customer model): what's under the clothes worked out from the
        // meshes (SkinCover; customers dressed alike share the mesh). Else an older look's parts (BodySkin, Covers).
        if (PlayerBody.HasWholeBody(renderers))
        {
            float hem = float.NegativeInfinity;
            foreach (var r in wornRenderers)
            {
                int g = set.IndexOfMesh(r.gameObject.name, out var role);
                if (g >= 0 && role == PlayerBody.MeshRole.Main && set.garments[g].hidesSkinBelow)
                    hem = Mathf.Max(hem, PlayerBody.HemOf(set.garments[g], SkinCover.LowestPoint(r, DesignWrap.BodyRootOf(r))));
            }
            foreach (var r in renderers)
            {
                if (r == null || set.IndexOfMesh(r.gameObject.name) >= 0 || !PlayerBody.IsSkinName(r.gameObject.name)) continue;
                SkinCover.Apply(r, DesignWrap.BodyRootOf(r), wornRenderers, hem, inside);
                Tint(r, skin);
            }
            return true;
        }
        if (!TryGetComponent<BodySkin>(out var body))
        {
            body = GetComponentInChildren<BodySkin>(true);
            if (body == null) body = gameObject.AddComponent<BodySkin>();
        }
        if (body.HasParts)
        {
            body.Show(covered);
            foreach (var r in body.Renderers) Tint(r, skin);
        }
        else
            foreach (var r in renderers)
                if (r != null && set.IndexOfMesh(r.gameObject.name) < 0 && LooksLikeSkin(r.gameObject.name)) Tint(r, skin);
        return true;
    }

    /// <summary>Every clothing set customers can wear (set by CustomerManager): a mesh in any of them is clothing.</summary>
    public static System.Collections.Generic.IReadOnlyList<ClothingSet> KnownSets;
    private static readonly System.Collections.Generic.Dictionary<string, bool> clothingNames = new();

    private static bool IsAnyClothing(string meshName)
    {
        if (KnownSets == null || string.IsNullOrEmpty(meshName)) return false;
        if (clothingNames.TryGetValue(meshName, out bool known)) return known;
        bool found = false;
        foreach (var s in KnownSets) if (s != null && s.IndexOfMesh(meshName) >= 0) { found = true; break; }
        clothingNames[meshName] = found;
        return found;
    }

    private static bool LooksLikeSkin(string n) =>
        n == "Body" || n == "Head" || n == "Skin" || n.EndsWith("_Body") || n.EndsWith("_Head");

    // Tinting with a MaterialPropertyBlock takes a renderer off the SRP Batcher (the slow draw path: with a few
    // hundred customers, most of the frame). Instead, a shared copy of the material in that color: customers in
    // the same color share it, and everything stays batched.
    private static readonly System.Collections.Generic.Dictionary<(Material, Color32), Material> tinted = new();
    private static readonly System.Collections.Generic.Dictionary<Material, Material> untinted = new(); // copy -> original

    private static void Tint(Renderer r, Color c, int slot = -1)
    {
        var mats = r.sharedMaterials;
        if (mats == null || mats.Length == 0) return;
        int from = slot < 0 ? 0 : slot, to = slot < 0 ? mats.Length : slot + 1;
        if (from >= mats.Length) return;
        Color32 key = c;
        key = new Color32((byte)(key.r & ~3), (byte)(key.g & ~3), (byte)(key.b & ~3), key.a); // (near-identical colors share)
        c = key;
        bool changed = false;
        for (int i = from; i < to && i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null) continue;
            if (untinted.TryGetValue(m, out var original)) m = original;
            if (!tinted.TryGetValue((m, key), out var copy) || copy == null)
            {
                copy = new Material(m) { name = m.name + " (tint)" };
                if (copy.HasProperty(BaseColorId)) copy.SetColor(BaseColorId, c);
                if (copy.HasProperty(ColorId)) copy.SetColor(ColorId, c);
                tinted[(m, key)] = copy;
                untinted[copy] = m;
            }
            if (mats[i] != copy) { mats[i] = copy; changed = true; }
        }
        if (changed) r.sharedMaterials = mats;
    }

    /// <summary>
    /// Something pushed in front of them (a stroller): at a child called "PushAnchor" if the look has one,
    /// else on the floor in front of them, facing the way they face. Null: nothing.
    /// </summary>
    public void SetPush(GameObject model, Vector3 turn = default)
    {
        if (pushed != null) Destroy(pushed);
        pushed = model;
        pushHandle = pushLeft = pushRight = null;
        UpdateHands(model != null);
        if (model == null) return;
        pushHandle = FindChild(model.transform, "Handle");
        pushLeft = FindChild(model.transform, "LeftGrip");
        pushRight = FindChild(model.transform, "RightGrip");
        if (pushHandle == null && (pushLeft == null || pushRight == null) && warnedNoHandle.Add(model.name))
            Debug.LogWarning($"[CustomerView] The stroller '{model.name}' has no child called \"Handle\" (an empty at the middle " +
                             "of its handlebar, blue arrow pointing into the stroller, red arrow to the right): hands aren't put on " +
                             "it. Or add \"LeftGrip\" and \"RightGrip\".", model);
        SetLayer(model);
        foreach (var c in model.GetComponentsInChildren<Collider>(true)) Destroy(c);
        foreach (var b in model.GetComponentsInChildren<Rigidbody>(true)) Destroy(b);
        var t = model.transform;
        var me = transform;
        Quaternion own = t.localRotation; // the model's own turn (Blender's -90 on X) kept
        Vector3 size = t.localScale;
        // Level, facing the way they face (plus Stroller Turn), at the PushAnchor's spot (on the floor in front
        // without one). Not under a bone: it rolls along, it doesn't bob with an arm.
        Transform anchor = FindChild(me, "PushAnchor");
        Vector3 at = anchor != null ? anchor.position : me.position - Vector3.up * lift + me.forward * 0.75f;
        t.SetParent(me, false);
        t.position = at;
        t.localRotation = Quaternion.Euler(turn) * own;
        t.localScale = size;
    }

    // Hands on the stroller's handle (IK, on the Animator's own object): only while they have one, so the
    // customers without one don't run it. Letting go: it fades the push out, then removes itself.
    private void UpdateHands(bool pushing)
    {
        if (animator == null || !animator.isHuman) return;
        animator.TryGetComponent<HandsOnHandle>(out var hands);
        if (pushing)
        {
            if (hands == null) hands = animator.gameObject.AddComponent<HandsOnHandle>();
            hands.Source = StrollerGrips;
            hands.RemoveWhenDone = false;
        }
        else if (hands != null) hands.RemoveWhenDone = true;
    }

    /// <summary>
    /// Show this many shopping bags: at a child called "BagAnchor" if the look has one, else at their
    /// right side; each extra bag hangs a little further along. No prefab: a small paper-bag box.
    /// </summary>
    public void SetBags(int count, GameObject prefab, bool randomColors = false, Vector3 turn = default)
    {
        while (bags.Count > count) { Destroy(bags[^1]); bags.RemoveAt(bags.Count - 1); }
        Transform anchor = FindChild(transform, "BagAnchor");
        if (anchor == null && count > 0 && warnedNoAnchor.Add(name))
            Debug.LogWarning($"[CustomerView] '{name}' has no child called \"BagAnchor\": bags are held at its side and don't " +
                             "move with the hand. Add one under the (exposed) hand bone.", this);
        while (bags.Count < count)
        {
            int i = bags.Count;
            GameObject bag;
            if (prefab != null) bag = Instantiate(prefab);
            else
            {
                bag = GameObject.CreatePrimitive(PrimitiveType.Cube);
                bag.transform.localScale = new Vector3(0.12f, 0.3f, 0.25f);
                var r = bag.GetComponent<Renderer>();
                PlainLook.Apply(r, new Color(0.78f, 0.62f, 0.42f));
            }
            bag.name = "Bag";
            SetLayer(bag);
            if (randomColors) PaintBag(bag, i);
            foreach (var c in bag.GetComponentsInChildren<Collider>(true)) Destroy(c);
            var t = bag.transform;
            if (anchor != null)
            {
                // Hanging from the hand: follows the hand every frame, but stays upright and turned the way they
                // face (a hand bone's axes are anything: parenting under it turned bags upside down).
                t.SetParent(transform, false);
                (hanger ??= gameObject.AddComponent<BagHanger>()).Set(anchor, transform, turn);
                hanger.Add(t);
            }
            else
            {
                // Placed in the world, beside their hand, then attached keeping that (the plain capsule is
                // scaled, so local positions under it would land inside the body).
                var me = transform;
                Vector3 feet = me.position - Vector3.up * lift;
                t.SetPositionAndRotation(
                    feet + Vector3.up * 0.6f + me.right * (0.42f + 0.07f * i) + me.forward * (0.12f * i - 0.06f),
                    me.rotation * (prefab != null ? prefab.transform.localRotation : Quaternion.identity)); // the model's own turn (Blender's -90 on X) kept
                if (prefab == null) t.localScale = new Vector3(0.12f, 0.3f, 0.25f);
                t.SetParent(me, true);
            }
            bags.Add(bag);
        }
    }

    // A color from the palette, picked from who they are and which bag it is (so every machine agrees
    // without sending it). Painted where the bag has Paint Parts, else all over.
    private void PaintBag(GameObject bag, int index)
    {
        int n = PaintPalette.Instance != null ? PaintPalette.Instance.Count : 0;
        if (n == 0) return;
        uint h = unchecked((uint)Id * 2654435761u ^ (uint)(index + 1) * 40503u);
        h ^= h >> 15;
        byte color = (byte)(1 + h % (uint)n);
        if (PaintParts.ZonesOf(bag).Count > 0) PaintParts.ApplySet(bag, PaintSet.All(color));
        else foreach (var r in bag.GetComponentsInChildren<Renderer>()) PaintPalette.Apply(r, -1, color);
    }

    private static Transform FindChild(Transform root, string name)
    {
        foreach (var t in root.GetComponentsInChildren<Transform>(true))
            if (string.Equals(t.name, name, System.StringComparison.OrdinalIgnoreCase)) return t;
        return null;
    }

    private static readonly HashSet<string> warnedNoAnchor = new();
    private BagHanger hanger;

    /// <summary>
    /// Bags hanging from a customer's hand: each frame (after the animation) at the BagAnchor, side by side,
    /// upright and facing the way the customer faces, plus Bag Turn. Only on customers with bags.
    /// </summary>
    private sealed class BagHanger : MonoBehaviour
    {
        private Transform anchor, root;
        private Quaternion turn = Quaternion.identity;
        private readonly List<(Transform t, Quaternion own)> hung = new();

        public void Set(Transform hand, Transform body, Vector3 extraTurn)
        {
            anchor = hand;
            root = body;
            turn = Quaternion.Euler(extraTurn);
        }

        public void Add(Transform bag) => hung.Add((bag, bag.localRotation)); // its prefab's own turn (Blender's -90)

        private void LateUpdate()
        {
            hung.RemoveAll(h => h.t == null);
            if (hung.Count == 0 || anchor == null || root == null) return;
            Quaternion face = Quaternion.Euler(0f, root.eulerAngles.y, 0f);
            Vector3 at = anchor.position;
            float scale = root.lossyScale.y; // a child's look is smaller: so's the spacing
            for (int i = 0; i < hung.Count; i++)
            {
                var (t, own) = hung[i];
                t.SetPositionAndRotation(at + face * new Vector3(0.07f * i * scale, 0f, (0.1f * i - 0.05f * (hung.Count - 1)) * scale),
                                         face * turn * own);
            }
        }
    }

    // Far away, cheaper (see CustomerManager's Distance Detail): the animator's graph is run by hand every few frames
    // (with the time since, so clips keep their pace), and no shadow.
    private int tier; // 0 near, 1 middle, 2 far
    private float animOwed;
    private Renderer[] lodRenderers;

    public void Detail(Vector3 cam, float midDistance, float farDistance, int midEvery, int farEvery, bool farShadows, int frame, float dt)
    {
        if (animator == null) return;
        if (tr == null) tr = transform;
        float d2 = (tr.position - cam).sqrMagnitude;
        int want = d2 > farDistance * farDistance ? 2 : d2 > midDistance * midDistance ? 1 : 0;
        if (want != tier)
        {
            lodRenderers ??= GetComponentsInChildren<Renderer>(true);
            var cast = want == 2 && !farShadows ? UnityEngine.Rendering.ShadowCastingMode.Off : UnityEngine.Rendering.ShadowCastingMode.On;
            foreach (var r in lodRenderers) if (r != null && r is SkinnedMeshRenderer) r.shadowCastingMode = cast;
            // Far: the animator's graph is updated by hand (a disabled animator doesn't pose the body). Back near:
            // the animator is switched off and on, which gives it a fresh graph running on game time again
            // (setting the old one back to game time left it frozen), keeping where its clips were.
            var graph = animator.playableGraph;
            if (want != 0)
            {
                if (graph.IsValid()) graph.SetTimeUpdateMode(UnityEngine.Playables.DirectorUpdateMode.Manual);
            }
            else if (tier != 0)
            {
                animator.keepAnimatorStateOnDisable = true;
                animator.writeDefaultValuesOnDisable = false;
                animator.enabled = false;
                animator.enabled = true;
            }
            animOwed = 0f;
            tier = want;
        }
        if (tier == 0) return;
        animOwed += dt;
        int every = Mathf.Max(1, tier == 2 ? farEvery : midEvery);
        if ((frame + Id) % every != 0) return; // (spread over the frames)
        if (!Seen()) { animOwed = Mathf.Min(animOwed, 1f); return; } // off screen: nothing to animate
        var g = animator.playableGraph;
        if (!g.IsValid()) return;
        if (g.GetTimeUpdateMode() != UnityEngine.Playables.DirectorUpdateMode.Manual)
            g.SetTimeUpdateMode(UnityEngine.Playables.DirectorUpdateMode.Manual); // (a graph made again since)
        g.Evaluate(animOwed);
        animOwed = 0f;
    }

    private bool Seen()
    {
        lodRenderers ??= GetComponentsInChildren<Renderer>(true);
        foreach (var r in lodRenderers) if (r != null && r.isVisible) return true;
        return false;
    }

    /// <summary>Where the customer is now (the view eases there).</summary>
    public void SetTarget(Vector3 position, float yaw, bool snap = false)
    {
        target = position;
        targetYaw = yaw;
        if (snap) transform.SetPositionAndRotation(position + Vector3.up * lift, Quaternion.Euler(0f, yaw, 0f));
    }

    /// <summary>
    /// Ease toward where they are (called by the CustomerManager for every view in one loop, cheaper than an
    /// Update on each). Ease: this frame's 1 - e^(-dt·10); settle: 1 - e^(-dt·8).
    /// </summary>
    /// <summary>Where they're shown standing (feet), as of the last Tick: no transform read needed.</summary>
    public Vector3 Shown => shown - Vector3.up * lift;
    private Vector3 shown;
    private Transform tr;

    public void Tick(float dt, float ease, float settle)
    {
        if (bubble != null) UpdateBubble();
        if (tr == null) tr = transform;
        Vector3 goal = target + Vector3.up * lift;
        tr.GetPositionAndRotation(out Vector3 before, out Quaternion was);
        Quaternion want = Quaternion.Euler(0f, targetYaw, 0f);
        bool still = (goal - before).sqrMagnitude < 1e-6f && Quaternion.Angle(was, want) < 0.5f;
        Vector3 now = before;
        if (!still) // standing still: leave the transform alone (no change for the renderer to pick up)
        {
            now = (goal - before).sqrMagnitude > 9f
                ? goal // far behind (lost updates, a teleport): jump
                : Vector3.Lerp(before, goal, ease);
            tr.SetPositionAndRotation(now, Quaternion.Slerp(was, want, ease));
        }
        shown = now;

        if (!hasSpeed) return;
        Vector3 moved = now - before;
        moved.y = 0f;
        float speed = dt > 0f ? moved.magnitude / dt : 0f;
        if (speed < 0.01f && shownSpeed < 0.01f) return;
        shownSpeed = Mathf.Lerp(shownSpeed, speed, settle);
        animator.SetFloat(SpeedId, shownSpeed);
    }
}
