using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The phone's Bank app: borrow from the mall when money's short, lend to other teams at your own rate, answer
/// their offers, and see what's owed. The rules live on the EconomyManager (Loans): one loan at a time, paid
/// back from a share of every sale, the rest taken when it's due (even into the red), mall loans only when
/// money's low and dearer each time.
///
/// Setup: like the Help app (duplicate that app object under the phone prefab's screen and swap HelpApp for
/// this).
/// </summary>
public class BankApp : MonoBehaviour, IPhoneApp
{
    [SerializeField] private string appName = "Bank";
    [SerializeField] private Sprite icon;
    [SerializeField] private PhoneUI.Style style = new();
    [Tooltip("Team level needed to use it (0 or 1: from the start).")]
    [SerializeField, Min(0)] private int unlockLevel = 0;

    public string AppName => appName;
    public Sprite Icon => icon;
    public int Badge => Econ != null ? Econ.OffersTo(MyTeam).Count : 0;

    public string LockedReason => ProgressionManager.LevelOf(MyTeam) >= unlockLevel ? null : $"Level {unlockLevel}";

    private static EconomyManager Econ => EconomyManager.Instance != null && EconomyManager.Instance.IsSpawned ? EconomyManager.Instance : null;
    private static ulong MyTeam
    {
        get
        {
            var nm = NetworkManager.Singleton;
            return nm != null ? MallManager.GetTeamOf(nm.LocalClientId) : 0;
        }
    }

    private RectTransform content;
    private string shape;
    private float nextRefresh;
    private TMP_Text moneyText, dueText, messageText;
    private string borrowAmount = "", lendAmount = "", lendRate = "20";
    private string lastMessage = "";
    private float messageUntil;
    private bool hooked;

    public void OnAppOpened()
    {
        if (content == null) content = PhoneUI.ScrollPage((RectTransform)transform);
        if (!hooked && Econ != null) { Econ.BankMessage += OnBankMessage; hooked = true; }
        Build();
    }

    public void OnAppClosed() { }

    private void OnDestroy()
    {
        if (hooked && EconomyManager.Instance != null) EconomyManager.Instance.BankMessage -= OnBankMessage;
    }

    private void OnBankMessage(string text)
    {
        lastMessage = text;
        messageUntil = Time.unscaledTime + 5f;
        if (messageText != null) messageText.text = text;
    }

    // Rebuilt only when what's shown changes (rebuilding under the mouse eats clicks); the money and the
    // time left are updated in place.
    private void Update()
    {
        if (content == null || !content.gameObject.activeInHierarchy || Time.unscaledTime < nextRefresh) return;
        nextRefresh = Time.unscaledTime + 0.3f;
        if (PhoneUI.Typing()) { UpdateLive(); return; } // (not while typing an amount)
        if (Shape() != shape) Build();
        else UpdateLive();
    }

    private void UpdateLive()
    {
        var econ = Econ;
        if (econ == null) return;
        ulong team = MyTeam;
        if (moneyText != null) moneyText.text = $"Your money: <b>{Money(econ.GetTeamMoney(team))}</b>";
        if (dueText != null && econ.TryGetLoan(team, out var loan))
            dueText.text = $"Due in {EconomyManager.FormatWait(loan.due - econ.Now)}: whatever's still owed is taken then.";
        if (messageText != null && Time.unscaledTime > messageUntil && messageText.text.Length > 0) messageText.text = "";
    }

    private string Shape()
    {
        var econ = Econ;
        var mall = MallManager.Instance;
        if (econ == null || mall == null) return "none";
        ulong team = MyTeam;
        var sb = new System.Text.StringBuilder();
        if (econ.TryGetLoan(team, out var loan)) sb.Append($"L{loan.id}:{loan.owedCents};");
        foreach (var l in econ.LoansMadeBy(team)) sb.Append($"M{l.id}:{l.owedCents};");
        foreach (var o in econ.OffersTo(team)) sb.Append($"O{o.id};");
        foreach (var o in econ.OffersFrom(team)) sb.Append($"F{o.id};");
        sb.Append(econ.WhyNoMallLoan(team) ?? "ok").Append(econ.MallMaxFor(team)).Append(econ.MallRateFor(team));
        foreach (var t in OtherTeams()) sb.Append('T').Append(t);
        return sb.ToString();
    }

    private void Build()
    {
        shape = Shape();
        PhoneUI.Clear(content);
        moneyText = dueText = messageText = null;
        float y = style.padding, row = style.rowHeight;
        var econ = Econ;
        if (econ == null)
        {
            PhoneUI.Text(content, "The bank isn't open here.", y, row, style, true);
            content.sizeDelta = new Vector2(content.sizeDelta.x, y + row + style.padding);
            return;
        }
        ulong team = MyTeam;
        float half = Mathf.Max(60f, content.rect.width * 0.5f);

        moneyText = PhoneUI.Text(content, "", y, row, style);
        y += row;
        messageText = PhoneUI.Text(content, Time.unscaledTime < messageUntil ? lastMessage : "", y, row, style, true);
        y += row + style.spacing;

        // Your loan.
        if (econ.TryGetLoan(team, out var loan))
        {
            string from = loan.lender == EconomyManager.MallLender ? "the mall" : EconomyManager.TeamName(loan.lender);
            y = Heading("Your loan", y);
            PhoneUI.Text(content, $"You owe <b>{Cents(loan.owedCents)}</b> to {from}.", y, row, style);
            y += row;
            PhoneUI.Text(content, $"{econ.RepaySharePercent}% of each sale pays it back.", y, row, style, true);
            y += row;
            dueText = PhoneUI.Text(content, "", y, row, style, true);
            y += row;
            PhoneUI.Button(content, "Pay back what I can now", y, row, style, () => econ.PayLoanNow());
            y += row + style.spacing * 2f;
        }

        // Offers to you.
        var offersToMe = econ.OffersTo(team);
        if (offersToMe.Count > 0)
        {
            y = Heading("Loan offers", y);
            foreach (var o in offersToMe)
            {
                int id = o.id;
                PhoneUI.Text(content, $"{EconomyManager.TeamName(o.from)}: <b>${o.amount}</b> at {o.ratePercent}% " +
                                      $"(pay back {Money(Mathf.CeilToInt(o.amount * (1f + o.ratePercent / 100f)))})", y, row, style);
                y += row;
                PhoneUI.Button(content, "Accept", y, row, style, () => econ.AnswerOffer(id, true), -1f, half + style.spacing * 0.5f);
                PhoneUI.Button(content, "Decline", y, row, style, () => econ.AnswerOffer(id, false), half + style.spacing * 0.5f);
                y += row + style.spacing;
            }
            y += style.spacing;
        }

        // Borrow from the mall.
        y = Heading("Borrow from the mall", y);
        string why = econ.WhyNoMallLoan(team);
        if (why != null)
        {
            PhoneUI.Text(content, why, y, row * 1.5f, style, true);
            y += row * 1.5f;
        }
        else
        {
            float rate = econ.MallRateFor(team);
            PhoneUI.Text(content, $"Up to <b>${econ.MallMaxFor(team)}</b> at {Mathf.RoundToInt(rate * 100f)}% interest, " +
                                  $"due in {econ.LoanTermMinutes:0} min.", y, row * 1.5f, style, true);
            y += row * 1.5f;
            PhoneUI.Input(content, borrowAmount, "Amount ($)", y, style, 7, v => borrowAmount = v, -1f, half + style.spacing * 0.5f);
            PhoneUI.Button(content, "Borrow", y, row, style, () =>
            {
                if (int.TryParse(borrowAmount, out int amount)) econ.RequestMallLoan(amount);
                else OnBankMessage("Type an amount.");
            }, half + style.spacing * 0.5f);
            y += row;
        }
        y += style.spacing * 2f;

        // Lend to another team.
        var others = OtherTeams();
        y = Heading("Lend to another team", y);
        if (others.Count == 0)
        {
            PhoneUI.Text(content, "No other teams here right now.", y, row, style, true);
            y += row;
        }
        else
        {
            PhoneUI.Input(content, lendAmount, "Amount ($)", y, style, 7, v => lendAmount = v, -1f, half + style.spacing * 0.5f);
            PhoneUI.Input(content, lendRate, $"Interest % (0-{econ.MaxPlayerRatePercent})", y, style, 3, v => lendRate = v, half + style.spacing * 0.5f);
            y += row + style.spacing;
            var offered = new HashSet<ulong>();
            foreach (var o in econ.OffersFrom(team)) offered.Add(o.to);
            foreach (var other in others)
            {
                ulong to = other;
                PhoneUI.Text(content, EconomyManager.TeamName(to), y, row, style, false, TextAlignmentOptions.Left, -1f, half);
                if (offered.Contains(to))
                {
                    int offerId = 0;
                    foreach (var o in econ.OffersFrom(team)) if (o.to == to) offerId = o.id;
                    PhoneUI.Button(content, "Cancel offer", y, row, style, () => econ.CancelOffer(offerId), half + style.spacing * 0.5f);
                }
                else if (econ.TryGetLoan(to, out _))
                    PhoneUI.Text(content, "Has a loan", y, row, style, true, TextAlignmentOptions.Right, half);
                else
                    PhoneUI.Button(content, "Offer loan", y, row, style, () =>
                    {
                        if (!int.TryParse(lendAmount, out int amount)) { OnBankMessage("Type an amount."); return; }
                        if (!int.TryParse(lendRate, out int ratePercent)) { OnBankMessage("Type the interest (%)."); return; }
                        econ.OfferLoan(to, amount, ratePercent);
                    }, half + style.spacing * 0.5f);
                y += row + style.spacing;
            }
        }

        // What others owe you.
        var made = econ.LoansMadeBy(team);
        if (made.Count > 0)
        {
            y += style.spacing;
            y = Heading("Owed to you", y);
            foreach (var l in made)
            {
                PhoneUI.Text(content, $"{EconomyManager.TeamName(l.borrower)}: {Cents(l.owedCents)}", y, row, style);
                y += row;
            }
        }

        content.sizeDelta = new Vector2(content.sizeDelta.x, y + style.padding);
        UpdateLive();
    }

    private float Heading(string text, float y)
    {
        PhoneUI.Text(content, $"<b>{text}</b>", y, style.rowHeight, style);
        return y + style.rowHeight;
    }

    // Teams with a store, other than yours.
    private static List<ulong> OtherTeams()
    {
        var list = new List<ulong>();
        var mall = MallManager.Instance;
        if (mall == null) return list;
        ulong mine = MyTeam;
        foreach (var plot in mall.Plots)
            if (plot != null && plot.HasOwner && plot.OwnerTeamId != mine && !list.Contains(plot.OwnerTeamId) &&
                mall.GetTeamMembers(plot.OwnerTeamId).Count > 0)
                list.Add(plot.OwnerTeamId);
        return list;
    }

    private static string Money(int dollars) => dollars < 0 ? $"<color=#f77>-${-dollars}</color>" : $"${dollars}";
    private static string Cents(int cents) => $"${cents / 100}.{cents % 100:00}";
}
