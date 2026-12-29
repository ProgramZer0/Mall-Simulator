using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// The loading screen over everything while the mall gets ready (the save loading, stores given out, everyone
/// arriving): see MallManager.PlayReady. Players can't look or walk until it goes.
///
/// Setup: none needed, it builds a plain one (dark, "Getting the mall ready..."). To use your own, put a
/// LoadingScreen in the game scene with Screen set to your full-screen panel (on a Canvas, hidden), and
/// optionally Status Text.
/// </summary>
public class LoadingScreen : MonoBehaviour
{
    [Tooltip("Your loading screen (a full-screen panel on a Canvas). Empty: a plain one is built.")]
    [SerializeField] private GameObject screen;
    [Tooltip("Optional: a text on it for the message (dots are added while waiting).")]
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private string message = "Getting the mall ready";
    [SerializeField] private Color backgroundColor = new(0.06f, 0.07f, 0.09f, 1f);

    private static LoadingScreen instance;
    private bool showing;

    private void Awake()
    {
        if (instance != null && instance != this) { Destroy(this); return; }
        instance = this;
        if (screen == null) Build();
        screen.SetActive(false);
    }

    private void OnDestroy()
    {
        if (instance == this) instance = null;
    }

    /// <summary>Show or hide it (made on first use if the scene has none).</summary>
    public static void Show(bool on)
    {
        if (instance == null)
        {
            if (!on) return;
            new GameObject("Loading Screen").AddComponent<LoadingScreen>();
        }
        instance.SetShowing(on);
    }

    private void SetShowing(bool on)
    {
        if (showing == on) return;
        showing = on;
        if (screen != null) screen.SetActive(on);
    }

    private void Update()
    {
        if (!showing || statusText == null) return;
        int dots = (int)(Time.unscaledTime * 2f) % 4;
        statusText.text = message + new string('.', dots);
    }

    private void Build()
    {
        var canvasGo = new GameObject("Loading Screen Canvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        canvasGo.transform.SetParent(transform, false);
        var canvas = canvasGo.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 32000; // over every other screen
        var scaler = canvasGo.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);

        var panel = new GameObject("Background", typeof(RectTransform), typeof(Image));
        panel.transform.SetParent(canvasGo.transform, false);
        var rt = (RectTransform)panel.transform;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
        panel.GetComponent<Image>().color = backgroundColor;

        var textGo = new GameObject("Status", typeof(RectTransform));
        textGo.transform.SetParent(panel.transform, false);
        var trt = (RectTransform)textGo.transform;
        trt.anchorMin = new Vector2(0.1f, 0.4f);
        trt.anchorMax = new Vector2(0.9f, 0.6f);
        trt.offsetMin = trt.offsetMax = Vector2.zero;
        var text = textGo.AddComponent<TextMeshProUGUI>();
        text.alignment = TextAlignmentOptions.Center;
        text.fontSize = 48f;
        text.color = Color.white;
        text.text = message;
        statusText = text;

        screen = canvasGo;
    }
}
