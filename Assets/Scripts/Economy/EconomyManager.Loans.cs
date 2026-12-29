using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Loans (the Bank app): borrowing from the mall, or from another team at the rate they offer.
///
/// - One loan at a time per team (from the mall or a player).
/// - Paid back by itself: a share of every sale (Repay Share) goes to the lender until it's paid. Whatever's
///   still owed when it's due is taken all at once, even if that puts the team below zero.
/// - Mall loans, kept rare: only when the team's money is under Mall Loan Below, up to Mall Loan Max (more with
///   level), each one dearer than the last (Mall Loan Rate + Rate Rise Per Loan), and none for a while after one's
///   paid back (Mall Loan Cooldown).
/// - Player loans: a team offers an amount at its own rate; the other team accepts or declines (offers run out
///   after a couple of minutes). The lender must have the money.
/// </summary>
public partial class EconomyManager
{
    [Header("Loans (Bank app)")]
    [Tooltip("A mall loan only when the team has less than this ($).")]
    [SerializeField, Min(0)] private int mallLoanBelow = 1000;
    [Tooltip("Most a team can borrow from the mall at level 1 ($).")]
    [SerializeField, Min(0)] private int mallLoanMax = 500;
    [Tooltip("...plus this much more per level above 1 ($).")]
    [SerializeField, Min(0)] private int mallLoanMaxPerLevel = 250;
    [Tooltip("Interest on a team's first mall loan (0.3 = pay back 130%).")]
    [SerializeField, Range(0f, 2f)] private float mallLoanRate = 0.3f;
    [Tooltip("Each mall loan the team has had before adds this to the rate.")]
    [SerializeField, Range(0f, 1f)] private float rateRisePerLoan = 0.1f;
    [Tooltip("No new mall loan for this long after one is paid back (minutes).")]
    [SerializeField, Min(0f)] private float mallLoanCooldownMinutes = 20f;
    [Tooltip("Share of every sale that goes to paying the loan back.")]
    [SerializeField, Range(0.05f, 1f)] private float repayShare = 0.25f;
    [Tooltip("When a loan is due (minutes after it's taken): what's still owed is taken then, even into the red.")]
    [SerializeField, Min(1f)] private float loanTermMinutes = 30f;
    [Tooltip("Most interest a player can ask for (percent).")]
    [SerializeField, Range(0, 200)] private int maxPlayerRatePercent = 100;
    [Tooltip("How long a player's loan offer stands (seconds).")]
    [SerializeField, Min(10f)] private float offerSeconds = 120f;

    public const ulong MallLender = ulong.MaxValue;

    public struct Loan : INetworkSerializable, IEquatable<Loan>
    {
        public int id;
        public ulong borrower, lender; // lender MallLender: the mall
        public int totalCents, owedCents;
        public double due;             // server time

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref id);
            s.SerializeValue(ref borrower);
            s.SerializeValue(ref lender);
            s.SerializeValue(ref totalCents);
            s.SerializeValue(ref owedCents);
            s.SerializeValue(ref due);
        }

        public bool Equals(Loan o) => id == o.id && owedCents == o.owedCents && due == o.due && borrower == o.borrower;
    }

    public struct LoanOffer : INetworkSerializable, IEquatable<LoanOffer>
    {
        public int id;
        public ulong from, to;
        public int amount;      // dollars
        public int ratePercent;
        public double expires;  // server time

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref id);
            s.SerializeValue(ref from);
            s.SerializeValue(ref to);
            s.SerializeValue(ref amount);
            s.SerializeValue(ref ratePercent);
            s.SerializeValue(ref expires);
        }

        public bool Equals(LoanOffer o) => id == o.id;
    }

    // Per team: mall loans had so far, and when the next one may be taken (server time).
    public struct BankRecord : INetworkSerializable, IEquatable<BankRecord>
    {
        public ulong team;
        public int mallLoans;
        public double cooldownUntil;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref team);
            s.SerializeValue(ref mallLoans);
            s.SerializeValue(ref cooldownUntil);
        }

        public bool Equals(BankRecord o) => team == o.team && mallLoans == o.mallLoans && cooldownUntil == o.cooldownUntil;
    }

    private NetworkList<Loan> loans;
    private NetworkList<LoanOffer> offers;
    private NetworkList<BankRecord> bank;
    private int nextLoanId = 1;
    private float nextLoanCheck;

    /// <summary>Loans or offers changed (the Bank app redraws).</summary>
    public event Action LoansChanged;

    private void CreateLoanLists()
    {
        loans = new NetworkList<Loan>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        offers = new NetworkList<LoanOffer>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        bank = new NetworkList<BankRecord>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    }

    private void HookLoans(bool on)
    {
        if (on)
        {
            loans.OnListChanged += OnLoansListChanged;
            offers.OnListChanged += OnOffersListChanged;
            bank.OnListChanged += OnBankListChanged;
        }
        else
        {
            loans.OnListChanged -= OnLoansListChanged;
            offers.OnListChanged -= OnOffersListChanged;
            bank.OnListChanged -= OnBankListChanged;
        }
    }

    private void OnLoansListChanged(NetworkListEvent<Loan> e) => LoansChanged?.Invoke();
    private void OnOffersListChanged(NetworkListEvent<LoanOffer> e) => LoansChanged?.Invoke();
    private void OnBankListChanged(NetworkListEvent<BankRecord> e) => LoansChanged?.Invoke();

    /* ========================= QUERIES (anyone) ========================= */

    public double Now => IsSpawned ? NetworkManager.ServerTime.Time : 0d;

    /// <summary>The team's loan (from the mall or a player), if it has one.</summary>
    public bool TryGetLoan(ulong team, out Loan loan)
    {
        if (loans != null)
            foreach (var l in loans) if (l.borrower == team) { loan = l; return true; }
        loan = default;
        return false;
    }

    /// <summary>Loans this team has made to others (still being paid back).</summary>
    public List<Loan> LoansMadeBy(ulong team)
    {
        var list = new List<Loan>();
        if (loans != null) foreach (var l in loans) if (l.lender == team) list.Add(l);
        return list;
    }

    /// <summary>Offers waiting for this team to answer.</summary>
    public List<LoanOffer> OffersTo(ulong team)
    {
        var list = new List<LoanOffer>();
        if (offers != null) foreach (var o in offers) if (o.to == team && o.expires > Now) list.Add(o);
        return list;
    }

    /// <summary>Offers this team has made that are still waiting.</summary>
    public List<LoanOffer> OffersFrom(ulong team)
    {
        var list = new List<LoanOffer>();
        if (offers != null) foreach (var o in offers) if (o.from == team && o.expires > Now) list.Add(o);
        return list;
    }

    private BankRecord RecordOf(ulong team)
    {
        if (bank != null) foreach (var b in bank) if (b.team == team) return b;
        return new BankRecord { team = team };
    }

    /// <summary>The mall's rate for this team's next loan (0.3 = 30%).</summary>
    public float MallRateFor(ulong team) => mallLoanRate + rateRisePerLoan * RecordOf(team).mallLoans;

    /// <summary>The most this team may borrow from the mall now.</summary>
    public int MallMaxFor(ulong team) => mallLoanMax + mallLoanMaxPerLevel * Mathf.Max(0, ProgressionManager.LevelOf(team) - 1);

    public int RepaySharePercent => Mathf.RoundToInt(repayShare * 100f);
    public float LoanTermMinutes => loanTermMinutes;
    public int MaxPlayerRatePercent => maxPlayerRatePercent;

    /// <summary>Why this team can't borrow from the mall now (null: it can).</summary>
    public string WhyNoMallLoan(ulong team)
    {
        if (TryGetLoan(team, out _)) return "Pay back your loan first.";
        double wait = RecordOf(team).cooldownUntil - Now;
        if (wait > 0d) return $"The mall will lend again in {FormatWait(wait)}.";
        if (GetTeamMoney(team) >= mallLoanBelow) return $"The mall only lends to stores with less than ${mallLoanBelow}.";
        return null;
    }

    public static string FormatWait(double seconds)
    {
        int s = Mathf.Max(0, Mathf.CeilToInt((float)seconds));
        return s >= 60 ? $"{s / 60}m {s % 60:00}s" : $"{s}s";
    }

    /* ========================= ASKING (clients) ========================= */

    public void RequestMallLoan(int amount) => MallLoanRpc(amount);
    public void OfferLoan(ulong toTeam, int amount, int ratePercent) => OfferLoanRpc(toTeam, amount, ratePercent);
    public void AnswerOffer(int offerId, bool accept) => AnswerOfferRpc(offerId, accept);
    public void CancelOffer(int offerId) => CancelOfferRpc(offerId);
    public void PayLoanNow() => PayLoanNowRpc();

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void MallLoanRpc(int amount, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        string why = WhyNoMallLoan(team);
        int max = MallMaxFor(team);
        if (why == null && (amount <= 0 || amount > max)) why = $"You can borrow $1 to ${max}.";
        if (why != null) { BankMessageRpc(why, RpcTarget.Single(sender, RpcTargetUse.Temp)); return; }

        float rate = MallRateFor(team);
        ServerStartLoan(team, MallLender, amount, rate);
        var rec = RecordOf(team);
        rec.mallLoans++;
        SetRecord(rec);
        Notify(team, $"Mall loan: ${amount}", $"Pay back ${Mathf.CeilToInt(amount * (1f + rate))}: {RepaySharePercent}% of each sale until it's paid.");
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void OfferLoanRpc(ulong toTeam, int amount, int ratePercent, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        string why = null;
        if (toTeam == team) why = "That's your own team.";
        else if (amount <= 0) why = "Type an amount.";
        else if (ratePercent < 0 || ratePercent > maxPlayerRatePercent) why = $"Interest can be 0% to {maxPlayerRatePercent}%.";
        else if (GetTeamMoney(team) < amount) why = "You don't have that much.";
        else if (TryGetLoan(toTeam, out _)) why = "They already have a loan.";
        else foreach (var o in OffersFrom(team)) if (o.to == toTeam) { why = "You've already offered them one."; break; }
        if (why != null) { BankMessageRpc(why, RpcTarget.Single(sender, RpcTargetUse.Temp)); return; }

        offers.Add(new LoanOffer { id = nextLoanId++, from = team, to = toTeam, amount = amount, ratePercent = ratePercent, expires = Now + offerSeconds });
        Notify(toTeam, "Loan offer", $"${amount} at {ratePercent}% from {TeamName(team)}. Open the Bank app to answer.");
        BankMessageRpc("Offer sent.", RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void AnswerOfferRpc(int offerId, bool accept, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        int i = OfferIndex(offerId);
        if (i < 0 || offers[i].to != team) return;
        var o = offers[i];
        offers.RemoveAt(i);
        if (!accept || o.expires <= Now) { Notify(o.from, "Loan offer declined", $"{TeamName(team)} said no to ${o.amount}."); return; }

        string why = TryGetLoan(team, out _) ? "You already have a loan." : GetTeamMoney(o.from) < o.amount ? "They don't have that much any more." : null;
        if (why != null) { BankMessageRpc(why, RpcTarget.Single(sender, RpcTargetUse.Temp)); return; }

        ServerAddMoney(o.from, -o.amount);
        ServerStartLoan(team, o.from, o.amount, o.ratePercent / 100f);
        Notify(o.from, "Loan accepted", $"{TeamName(team)} borrowed ${o.amount}. {RepaySharePercent}% of their sales come to you until it's paid.");
        Notify(team, $"Loan: ${o.amount}", $"From {TeamName(o.from)} at {o.ratePercent}%.");
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void CancelOfferRpc(int offerId, RpcParams p = default)
    {
        ulong team = MallManager.GetTeamOf(p.Receive.SenderClientId);
        int i = OfferIndex(offerId);
        if (i >= 0 && offers[i].from == team) offers.RemoveAt(i);
    }

    // Pay back as much as you can now (from the money you have; never into the red this way).
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void PayLoanNowRpc(RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        int i = LoanIndexOf(team);
        if (i < 0) return;
        int have = Mathf.Max(0, GetTeamMoney(team)) * 100;
        int pay = Mathf.Min(have, loans[i].owedCents);
        if (pay <= 0) { BankMessageRpc("You don't have any money to pay with.", RpcTarget.Single(sender, RpcTargetUse.Temp)); return; }
        ServerAddMoney(team, -Mathf.CeilToInt(pay / 100f));
        ServerPay(i, pay);
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void BankMessageRpc(string text, RpcParams p = default) => BankMessage?.Invoke(text);

    /// <summary>A reply for this player from the bank ("Offer sent.", why not...).</summary>
    public event Action<string> BankMessage;

    /* ========================= HOST ========================= */

    private void ServerStartLoan(ulong borrower, ulong lender, int amount, float rate)
    {
        ServerAddMoney(borrower, amount);
        int total = Mathf.CeilToInt(amount * 100f * (1f + Mathf.Max(0f, rate)));
        loans.Add(new Loan { id = nextLoanId++, borrower = borrower, lender = lender, totalCents = total, owedCents = total, due = Now + loanTermMinutes * 60f });
    }

    /// <summary>Host, from a sale: the borrower's share of it goes to paying their loan.</summary>
    public void ServerRepayFromSale(ulong team, int receivedCents)
    {
        if (!IsServer || receivedCents <= 0) return;
        int i = LoanIndexOf(team);
        if (i < 0) return;
        int share = Mathf.Min(loans[i].owedCents, Mathf.CeilToInt(receivedCents * repayShare));
        if (share <= 0) return;
        ServerTakeCents(team, share);
        ServerPay(i, share);
    }

    // Paid this much (cents) of loan i: to the lender, and the loan's done when nothing's owed.
    private void ServerPay(int i, int cents)
    {
        var l = loans[i];
        if (l.lender != MallLender) ServerAddCents(l.lender, cents);
        l.owedCents -= cents;
        if (l.owedCents > 0) { loans[i] = l; return; }
        loans.RemoveAt(i);
        ServerLoanDone(l);
    }

    private void ServerLoanDone(Loan l)
    {
        if (l.lender == MallLender)
        {
            var rec = RecordOf(l.borrower);
            rec.cooldownUntil = Now + mallLoanCooldownMinutes * 60f;
            SetRecord(rec);
        }
        else Notify(l.lender, "Loan paid back", $"{TeamName(l.borrower)} has paid you back in full.");
        Notify(l.borrower, "Loan paid back", "You're all paid up.");
    }

    // Each second: offers that ran out go; loans that are due take what's still owed (into the red if need be).
    private void UpdateLoans()
    {
        if (!IsServer || !IsSpawned || loans == null || Time.unscaledTime < nextLoanCheck) return;
        nextLoanCheck = Time.unscaledTime + 1f;
        double now = Now;
        for (int i = offers.Count - 1; i >= 0; i--) if (offers[i].expires <= now) offers.RemoveAt(i);
        for (int i = loans.Count - 1; i >= 0; i--)
        {
            var l = loans[i];
            if (l.due > now) continue;
            int dollars = Mathf.CeilToInt(l.owedCents / 100f);
            ServerAddMoney(l.borrower, -dollars); // (may go below zero)
            Notify(l.borrower, "Loan due", $"The ${dollars} still owed was taken.", alarm: true);
            ServerPay(i, l.owedCents);
        }
    }

    private int LoanIndexOf(ulong team)
    {
        for (int i = 0; i < loans.Count; i++) if (loans[i].borrower == team) return i;
        return -1;
    }

    private int OfferIndex(int id)
    {
        for (int i = 0; i < offers.Count; i++) if (offers[i].id == id) return i;
        return -1;
    }

    private void SetRecord(BankRecord rec)
    {
        for (int i = 0; i < bank.Count; i++) if (bank[i].team == rec.team) { bank[i] = rec; return; }
        bank.Add(rec);
    }

    private static void Notify(ulong team, string title, string body, bool alarm = false)
    {
        if (NotificationManager.Instance != null) NotificationManager.Instance.ServerNotifyTeamText(team, title, body, alarm);
    }

    /// <summary>A team as players know it: its members' names (or its store's name).</summary>
    public static string TeamName(ulong team)
    {
        var mall = MallManager.Instance;
        if (mall == null) return "another team";
        var names = new List<string>();
        foreach (var id in mall.GetTeamMembers(team)) names.Add(PlayerNameTag.NameOf(id));
        if (names.Count > 0) return string.Join(" & ", names);
        foreach (var plot in mall.Plots) if (plot != null && plot.HasOwner && plot.OwnerTeamId == team) return plot.DisplayName;
        return "another team";
    }

    /* ========================= SAVING ========================= */

    [Serializable]
    private struct SavedLoan { public ulong borrower, lender; public int total, owed; public float dueLeft; }
    [Serializable]
    private struct SavedBank { public ulong team; public int mallLoans; public float cooldownLeft; }

    private void CaptureLoans(SaveTeams teams, List<SavedLoan> savedLoans, List<SavedBank> savedBank)
    {
        double now = Now;
        foreach (var l in loans)
            savedLoans.Add(new SavedLoan
            {
                borrower = teams.Note(l.borrower), lender = l.lender == MallLender ? MallLender : teams.Note(l.lender),
                total = l.totalCents, owed = l.owedCents, dueLeft = (float)(l.due - now),
            });
        foreach (var b in bank)
            savedBank.Add(new SavedBank { team = teams.Note(b.team), mallLoans = b.mallLoans, cooldownLeft = (float)Math.Max(0d, b.cooldownUntil - now) });
    }

    private void RestoreLoans(SaveTeams teams, List<SavedLoan> savedLoans, List<SavedBank> savedBank)
    {
        double now = Now;
        loans.Clear();
        offers.Clear();
        bank.Clear();
        if (savedLoans != null)
            foreach (var s in savedLoans)
                loans.Add(new Loan
                {
                    id = nextLoanId++, borrower = teams.Map(s.borrower), lender = s.lender == MallLender ? MallLender : teams.Map(s.lender),
                    totalCents = s.total, owedCents = s.owed, due = now + Math.Max(0f, s.dueLeft),
                });
        if (savedBank != null)
            foreach (var b in savedBank)
                bank.Add(new BankRecord { team = teams.Map(b.team), mallLoans = b.mallLoans, cooldownUntil = now + b.cooldownLeft });
    }
}
