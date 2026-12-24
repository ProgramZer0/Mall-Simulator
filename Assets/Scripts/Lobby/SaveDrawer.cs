using TMPro;
using UnityEngine;

/// <summary>
/// One of the office's filing cabinets (the lobby): one save slot. It isn't used on its own: the player uses the
/// cabinets (SaveCabinets, F), then A/D brings them to each cabinet and its drawer opens by itself.
///
/// Setup, on each cabinet (any object of it; the cabinet's own top object is tidiest), under the SaveCabinets object:
/// - Slot: its save slot ("1" to "5").
/// - Drawer: the drawer's DoorMotion (Motion: Slide, the drawer under its leaf). No DoorNet: the cabinets open
///   it, for everyone.
/// - Files: the files in the drawer, shown when the slot has a save (an empty slot's drawer is empty).
/// - Info: the sign above the cabinet (shown while it's open), with Name Text and Played Text.
/// - View: where the camera goes while this cabinet is open (an empty, its blue arrow (Z) looking at the
///   cabinet). Leave it empty and the camera stays put.
/// </summary>
public class SaveDrawer : MonoBehaviour
{
    [SerializeField] private string slot = "1";
    [SerializeField] private DoorMotion drawer;
    [Tooltip("The files in the drawer: shown when this slot has a save.")]
    [SerializeField] private GameObject files;
    [Tooltip("The sign above the cabinet, shown while it's open. Empty: Name Text and Played Text are the sign " +
             "(turned on and faded themselves; they can be off in the scene).")]
    [SerializeField] private GameObject info;
    [Tooltip("The save's name (\"Caleb's Mall\").")]
    [SerializeField] private TMP_Text nameText;
    [Tooltip("When it was last played (\"Last played Dec 21, 2026  10:42 PM\").")]
    [SerializeField] private TMP_Text playedText;
    [Tooltip("Where the camera goes while this cabinet is open (its blue arrow looking at the cabinet).")]
    [SerializeField] private Transform view;
    [Tooltip("Seconds after the drawer starts opening before the sign fades in.")]
    [SerializeField, Min(0f)] private float signDelay = 0.4f;
    [Tooltip("Seconds the sign takes to fade in or out.")]
    [SerializeField, Min(0f)] private float signFadeSeconds = 0.25f;

    public string Slot => SaveFiles.Clean(slot);
    public bool HasDrawer => drawer != null;
    public Transform View => view;

    // The sign's fade: a CanvasGroup on Info if it has one, else every text on it (each back to its own alpha).
    // No Info: the name and played texts are the sign.
    private GameObject[] signObjects;
    private CanvasGroup signGroup;
    private TMP_Text[] signTexts;
    private float[] signAlphas;
    private bool signOpen;
    private float signOpenedAt;
    private float signShown; // 0 hidden .. 1 fully shown

    private void Awake()
    {
        if (info != null)
        {
            signObjects = new[] { info };
            signGroup = info.GetComponent<CanvasGroup>();
            signTexts = signGroup == null ? info.GetComponentsInChildren<TMP_Text>(true) : null;
        }
        else
        {
            var texts = new System.Collections.Generic.List<TMP_Text>();
            if (nameText != null) texts.Add(nameText);
            if (playedText != null && playedText != nameText) texts.Add(playedText);
            signTexts = texts.ToArray();
            signObjects = System.Array.ConvertAll(signTexts, t => t.gameObject);
        }
        if (signTexts != null)
        {
            signAlphas = new float[signTexts.Length];
            for (int i = 0; i < signTexts.Length; i++) signAlphas[i] = signTexts[i].alpha > 0.01f ? signTexts[i].alpha : 1f;
        }
        SetSign(0f);
        SetSignActive(false);
    }

    private bool HasSign => signObjects != null && signObjects.Length > 0;

    private void SetSignActive(bool on)
    {
        if (signObjects == null) return;
        foreach (var go in signObjects) if (go != null && go.activeSelf != on) go.SetActive(on);
    }

    private void Update()
    {
        if (!HasSign) return;
        float want = signOpen && Time.time - signOpenedAt >= signDelay ? 1f : 0f;
        if (Mathf.Approximately(signShown, want)) return;
        signShown = signFadeSeconds <= 0f ? want : Mathf.MoveTowards(signShown, want, Time.deltaTime / signFadeSeconds);
        SetSign(signShown);
        if (signShown <= 0f && !signOpen) SetSignActive(false);
    }

    private void SetSign(float a)
    {
        signShown = a;
        if (signGroup != null) { signGroup.alpha = a; return; }
        if (signTexts == null) return;
        for (int i = 0; i < signTexts.Length; i++)
            if (signTexts[i] != null) signTexts[i].alpha = signAlphas[i] * a;
    }

    /* ---------- shown (by SaveCabinets, on every machine) ---------- */

    internal void ShowOpen(bool open, bool instant)
    {
        if (drawer != null) drawer.SetOpen(open, 1f, instant);
        if (!HasSign || (open == signOpen && !instant)) return;
        signOpen = open;
        if (open)
        {
            // Shows Sign Delay after the drawer starts opening, fading in (a late joiner's: straight away).
            signOpenedAt = instant ? Time.time - signDelay : Time.time;
            SetSignActive(true);
            if (instant) SetSign(1f);
        }
        else if (instant) { SetSign(0f); SetSignActive(false); }
        // (closing otherwise fades out, then the sign's turned off)
    }

    internal void ShowFiles(bool hasSave)
    {
        if (files != null && files.activeSelf != hasSave) files.SetActive(hasSave);
    }

    internal void ShowInfo(string name, string played)
    {
        if (nameText != null) nameText.text = name;
        if (playedText != null) playedText.text = played;
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        if (view == null) return;
        Gizmos.color = new Color(1f, 0.8f, 0.3f, 0.9f);
        Gizmos.DrawWireSphere(view.position, 0.08f);
        Gizmos.DrawLine(view.position, view.position + view.forward * 0.6f);
    }
#endif
}
