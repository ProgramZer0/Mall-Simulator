using UnityEngine;

/// <summary>
/// Settings for the F1 bug report. Make one with Create > Mall Sim > Bug Report Settings and keep it at
/// Assets/Resources/BugReportSettings (it's loaded from there by name). Without it: F1 still works and only
/// saves the zip.
/// </summary>
[CreateAssetMenu(menuName = "Mall Sim/Bug Report Settings", fileName = "BugReportSettings")]
public class BugReportSettings : ScriptableObject
{
    [Tooltip("A Discord channel's webhook (Channel settings > Integrations > Webhooks > New Webhook > Copy URL). " +
             "Reports are posted there with the zip and screenshot attached. Empty: only saved to disk. Anyone with " +
             "the game build can read this, so use a channel just for reports.")]
    public string discordWebhook = "";
    [Tooltip("The key that opens the report box.")]
    public KeyCode key = KeyCode.F1;
    [Tooltip("Attach a screenshot (taken the moment the key is pressed, before the box shows).")]
    public bool screenshot = true;
    [Tooltip("How much of the end of the log files goes in (megabytes each; Discord takes about 10 MB a post).")]
    [Range(0.5f, 6f)] public float maxLogMegabytes = 3f;
    [Tooltip("Lines kept in memory from this session (with time stamps), for the report's own log.")]
    [Min(200)] public int keepLines = 4000;
}
