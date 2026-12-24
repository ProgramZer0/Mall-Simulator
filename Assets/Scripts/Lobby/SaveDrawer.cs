using TMPro;
using UnityEngine;

/// <summary>
/// One of the office's filing cabinets (the lobby): one save slot. The host opens it with F and the cabinets
/// take over (SaveCabinets: A/D to the next cabinet, F to pick, Esc to step back).
///
/// Setup, on each cabinet (on or above its collider), under the SaveCabinets object:
/// - Slot: its save slot ("1" to "5").
/// - Drawer: the drawer's DoorMotion (Motion: Slide, the drawer under its leaf). No DoorNet: the cabinets open
///   it, for everyone.
/// - Files: the files in the drawer, shown when the slot has a save (an empty slot's drawer is empty).
/// - Info: the sign above the cabinet (shown while it's open), with Name Text and Played Text.
/// - View: where the camera goes while this cabinet is open (an empty, its blue arrow (Z) looking at the
///   cabinet). Leave it empty and the camera stays put.
/// </summary>
public class SaveDrawer : MonoBehaviour, IPlayerUsable
{
    [SerializeField] private string slot = "1";
    [SerializeField] private DoorMotion drawer;
    [Tooltip("The files in the drawer: shown when this slot has a save.")]
    [SerializeField] private GameObject files;
    [Tooltip("The sign above the cabinet, shown while it's open.")]
    [SerializeField] private GameObject info;
    [Tooltip("The save's name (\"Caleb's Mall\").")]
    [SerializeField] private TMP_Text nameText;
    [Tooltip("When it was last played (\"Last played Dec 21, 2026  10:42 PM\").")]
    [SerializeField] private TMP_Text playedText;
    [Tooltip("Where the camera goes while this cabinet is open (its blue arrow looking at the cabinet).")]
    [SerializeField] private Transform view;

    private SaveCabinets cabinets;

    public string Slot => SaveFiles.Clean(slot);
    public Transform View => view;

    private void Awake()
    {
        if (info != null) info.SetActive(false);
    }

    private SaveCabinets Cabinets
    {
        get
        {
            if (cabinets == null) cabinets = GetComponentInParent<SaveCabinets>();
            return cabinets != null ? cabinets : SaveCabinets.Instance;
        }
    }

    public string Prompt(ulong clientId) => Cabinets != null ? Cabinets.PromptFor(this) : null;

    public void Use(ulong clientId)
    {
        if (Cabinets != null) Cabinets.Enter(this);
    }

    /* ---------- shown (by SaveCabinets, on every machine) ---------- */

    internal void ShowOpen(bool open, bool instant)
    {
        if (drawer != null) drawer.SetOpen(open, 1f, instant);
        if (info != null) info.SetActive(open);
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
