using System.Collections;
using System.Globalization;
using Edgehop.Logging;

namespace Edgehop.Network;

/// <summary>Windows Firewall network types (NET_FW_PROFILE2). A computer can be on several at once (one per network).</summary>
[Flags]
public enum FirewallProfiles
{
    None = 0,
    Domain = 1,
    Private = 2,
    Public = 4,
    All = Domain | Private | Public,
}

public enum FirewallProtocol
{
    Tcp = 6,
    Udp = 17,
}

/// <summary>What the check found, worst first where several network types fail.</summary>
public enum FirewallVerdict
{
    /// <summary>Allowed on every active network type, or the firewall is off there.</summary>
    Allowed,

    /// <summary>The firewall couldn't be read (another firewall product, COM failure): nothing is shown.</summary>
    Unknown,

    /// <summary>No rule lets it in. Fix adds one.</summary>
    NotAllowed,

    /// <summary>A block rule for Edgehop itself (the Windows prompt makes one per unticked network type). Fix narrows it.</summary>
    Blocked,

    /// <summary>A block rule for every program on that port. Fix can't help: only an administrator should remove it.</summary>
    BlockedByRule,

    /// <summary>"Block all incoming connections" is on: no allow rule counts.</summary>
    BlockAll,

    /// <summary>Group policy manages the firewall, so local rules are ignored.</summary>
    ManagedByPolicy,
}

/// <summary>One firewall rule, as far as the check needs it.</summary>
/// <param name="ForStoreApp">
/// Limited to Store (AppContainer) apps: the rule has an owner or a package (LocalUserOwner, LocalAppPackageId).
/// Such rules name no program and often allow every port, but never apply to a desktop app like Edgehop.
/// </param>
public sealed record FirewallRule(
    string Name, string? Program, bool Inbound, bool Allow, bool Enabled, FirewallProfiles Profiles, int Protocol, string? LocalPorts, string? Service,
    bool ForStoreApp = false);

/// <summary>The firewall's state for the active network types, read once per check.</summary>
public sealed record FirewallSnapshot(
    FirewallProfiles Active, FirewallProfiles Enabled, FirewallProfiles BlockAllInbound, FirewallProfiles DefaultAllowInbound,
    bool ManagedByPolicy, IReadOnlyList<FirewallRule> Rules);

/// <param name="Profiles">The active network types where it fails.</param>
/// <param name="BlockingRule">For <see cref="FirewallVerdict.BlockedByRule"/>: the rule's name.</param>
public sealed record FirewallResult(FirewallVerdict Verdict, FirewallProfiles Profiles, FirewallProtocol Protocol, int Port, string? BlockingRule = null)
{
    /// <summary>Fix applies to domain and private networks only; Edgehop is never opened up on public networks.</summary>
    public const FirewallProfiles FixableProfiles = FirewallProfiles.Domain | FirewallProfiles.Private;

    public bool IsProblem => Verdict is not (FirewallVerdict.Allowed or FirewallVerdict.Unknown);

    /// <summary>Fix would help: a missing or Edgehop-specific block on a domain or private network.</summary>
    public bool CanFix => Verdict is FirewallVerdict.NotAllowed or FirewallVerdict.Blocked && (Profiles & FixableProfiles) != 0;

    /// <summary>It fails (also) on a public network: the user should mark the network as private instead.</summary>
    public bool OnPublicNetwork => IsProblem && (Profiles & FirewallProfiles.Public) != 0;
}

/// <summary>
/// Checks whether Windows Defender Firewall lets Edgehop's port in on the network types this computer is on,
/// and fixes it with one UAC prompt (dev-plan.md, Phase 9). The installer runs without admin rights, so it
/// can't add the rule itself; Windows asks the first time Edgehop listens, and that answer only covers the
/// network types that were ticked.
///
/// Reading goes through the HNetCfg.FwPolicy2 COM object (late-bound: no reference, no admin rights needed).
/// Fixing runs this exe again elevated with <see cref="FixArgument"/>, which only ever changes rules for
/// this exe and this port.
/// </summary>
public static class FirewallCheck
{
    public const string FixArgument = "--fix-firewall";

    private const int NET_FW_IP_PROTOCOL_ANY = 256;
    private const int NET_FW_RULE_DIR_IN = 1;
    private const int NET_FW_ACTION_BLOCK = 0;
    private const int NET_FW_ACTION_ALLOW = 1;
    private const int NET_FW_MODIFY_STATE_GP_OVERRIDE = 1;
    private const int NET_FW_MODIFY_STATE_INBOUND_BLOCKED = 2;

    /// <summary>The name of the allow rule that Fix adds, e.g. "Edgehop (TCP 24850)".</summary>
    public static string RuleName(FirewallProtocol protocol, int port) =>
        string.Create(CultureInfo.InvariantCulture, $"Edgehop ({ProtocolName(protocol)} {port})");

    public static string ProtocolName(FirewallProtocol protocol) => protocol == FirewallProtocol.Tcp ? "TCP" : "UDP";

    // ---- Pure logic (unit tested) ----

    /// <summary>Decides, for every active network type with the firewall on, whether <paramref name="exe"/> may receive on the port.</summary>
    public static FirewallResult Evaluate(FirewallSnapshot snapshot, string exe, FirewallProtocol protocol, int port)
    {
        var worst = FirewallVerdict.Allowed;
        var failing = FirewallProfiles.None;
        string? blockingRule = null;

        foreach (var profile in (ReadOnlySpan<FirewallProfiles>)[FirewallProfiles.Domain, FirewallProfiles.Private, FirewallProfiles.Public])
        {
            if ((snapshot.Active & profile) == 0 || (snapshot.Enabled & profile) == 0)
                continue;

            var (verdict, rule) = EvaluateProfile(snapshot, profile, exe, protocol, port);
            if (verdict == FirewallVerdict.Allowed)
                continue;

            failing |= profile;
            if (verdict > worst)
            {
                worst = verdict;
                blockingRule = rule;
            }
        }

        return new FirewallResult(worst, failing, protocol, port, worst == FirewallVerdict.BlockedByRule ? blockingRule : null);
    }

    private static (FirewallVerdict Verdict, string? Rule) EvaluateProfile(
        FirewallSnapshot snapshot, FirewallProfiles profile, string exe, FirewallProtocol protocol, int port)
    {
        if ((snapshot.BlockAllInbound & profile) != 0)
            return (FirewallVerdict.BlockAll, null);

        // Block rules win over allow rules.
        var allowed = false;
        foreach (var rule in snapshot.Rules)
        {
            if (!Applies(rule, profile, exe, protocol, port))
                continue;

            if (!rule.Allow)
                return rule.Program is null ? (FirewallVerdict.BlockedByRule, rule.Name) : (FirewallVerdict.Blocked, null);

            allowed = true;
        }

        if (allowed || (snapshot.DefaultAllowInbound & profile) != 0)
            return (FirewallVerdict.Allowed, null);

        // With group policy in charge, local rules don't count and a new one wouldn't either.
        return (snapshot.ManagedByPolicy ? FirewallVerdict.ManagedByPolicy : FirewallVerdict.NotAllowed, null);
    }

    /// <summary>
    /// An enabled inbound rule for this network type that covers this program (or every program), protocol and port.
    /// A rule limited to a Windows service or to Store apps never covers Edgehop. Remote address and interface limits
    /// aren't evaluated.
    /// </summary>
    internal static bool Applies(FirewallRule rule, FirewallProfiles profile, string exe, FirewallProtocol protocol, int port) =>
        rule.Enabled && rule.Inbound && !rule.ForStoreApp
        && (rule.Profiles & profile) != 0
        && (rule.Service is null || rule.Service == "*")
        && (rule.Program is null || ProgramMatches(rule.Program, exe))
        && (rule.Protocol == NET_FW_IP_PROTOCOL_ANY || rule.Protocol == (int)protocol)
        && PortMatches(rule.LocalPorts, port);

    /// <summary>Same program: environment variables expanded, compared case-insensitively (Windows stores rule paths in lower case).</summary>
    internal static bool ProgramMatches(string ruleProgram, string exe)
    {
        try
        {
            var expanded = Path.GetFullPath(Environment.ExpandEnvironmentVariables(ruleProgram.Trim()));
            return string.Equals(expanded, Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// "*" (or empty) means any port; otherwise a comma-separated list of ports and ranges ("24850,24851", "24000-25000").
    /// Keywords such as "RPC" or "Teredo" never match.
    /// </summary>
    internal static bool PortMatches(string? localPorts, int port)
    {
        if (string.IsNullOrWhiteSpace(localPorts))
            return true;

        foreach (var part in localPorts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "*")
                return true;

            var dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var low)
                && int.TryParse(part.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var high))
            {
                if (port >= low && port <= high)
                    return true;
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var single) && single == port)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fix: the network types a block rule for this exe keeps after Fix (domain and private removed), or null if
    /// Fix leaves the rule alone. <see cref="FirewallProfiles.None"/> means the rule is disabled.
    /// Block rules for every program are never touched.
    /// </summary>
    internal static FirewallProfiles? NarrowBlockRule(FirewallRule rule, string exe, FirewallProtocol protocol, int port)
    {
        if (rule.Allow || rule.Program is null
            || !Applies(rule, FirewallProfiles.Domain, exe, protocol, port) && !Applies(rule, FirewallProfiles.Private, exe, protocol, port))
            return null;

        return rule.Profiles & ~FirewallResult.FixableProfiles;
    }

    /// <summary>The warning's title and text for a problem (<see cref="FirewallResult.IsProblem"/>).</summary>
    public static (string Title, string Detail) Describe(FirewallResult result)
    {
        var where = NetworkNames(result.Profiles);
        var port = string.Create(CultureInfo.InvariantCulture, $"{ProtocolName(result.Protocol)} port {result.Port}");
        var server = result.Protocol == FirewallProtocol.Tcp;
        var title = server ? $"Windows Firewall blocks Edgehop on {where}" : $"Windows Firewall blocks finding servers on {where}";
        var effect = server
            ? "Other computers can't connect to this one."
            : "Servers on the network don't show up in the list below. Connecting by address still works.";
        var publicAdvice = (result.Profiles == FirewallProfiles.Public ? " This network is" : " One of this computer's networks is") +
            " set to Public in Windows. If it's your home or office network, set it to Private in the network settings; Edgehop is never allowed on public networks.";

        var detail = result.Verdict switch
        {
            FirewallVerdict.NotAllowed or FirewallVerdict.Blocked when result.CanFix =>
                $"{effect} Fix allows Edgehop on {port} on domain and private networks. Windows asks for permission first." +
                (result.OnPublicNetwork ? publicAdvice : ""),
            FirewallVerdict.NotAllowed or FirewallVerdict.Blocked => effect + publicAdvice,
            FirewallVerdict.BlockedByRule =>
                $"{effect} The firewall rule \"{result.BlockingRule}\" blocks {port} for every program. Ask whoever manages this computer to remove it or to allow Edgehop.",
            FirewallVerdict.BlockAll =>
                $"{effect} Windows Firewall is set to block all incoming connections there. Turn that off in Windows Security, under Firewall & network protection.",
            FirewallVerdict.ManagedByPolicy =>
                $"{effect} Your organization manages Windows Firewall on this computer, so Edgehop can't add a rule. Ask your administrator to allow Edgehop on {port}.",
            _ => effect,
        };
        return (title, detail);
    }

    /// <summary>"domain networks", "domain and public networks", "domain, private and public networks".</summary>
    internal static string NetworkNames(FirewallProfiles profiles)
    {
        var names = new List<string>(3);
        if ((profiles & FirewallProfiles.Domain) != 0)
            names.Add("domain");
        if ((profiles & FirewallProfiles.Private) != 0)
            names.Add("private");
        if ((profiles & FirewallProfiles.Public) != 0)
            names.Add("public");

        return names.Count switch
        {
            0 => "this network",
            1 => $"{names[0]} networks",
            _ => $"{string.Join(", ", names[..^1])} and {names[^1]} networks",
        };
    }

    /// <summary>The command-line arguments for the elevated fix, e.g. "--fix-firewall tcp 24850".</summary>
    public static string FixArguments(FirewallProtocol protocol, int port) =>
        string.Create(CultureInfo.InvariantCulture, $"{FixArgument} {(protocol == FirewallProtocol.Tcp ? "tcp" : "udp")} {port}");

    /// <summary>Parses <see cref="FixArguments"/>. False for anything else, including a bad protocol or port.</summary>
    public static bool TryParseFixArguments(IReadOnlyList<string> args, out FirewallProtocol protocol, out int port)
    {
        protocol = default;
        port = 0;
        if (args.Count != 3 || !string.Equals(args[0], FixArgument, StringComparison.OrdinalIgnoreCase))
            return false;

        protocol = args[1].ToLowerInvariant() switch
        {
            "tcp" => FirewallProtocol.Tcp,
            "udp" => FirewallProtocol.Udp,
            _ => 0,
        };
        return protocol != 0
            && int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    // ---- Windows Firewall (COM) ----

    /// <summary>Reads the firewall state. Null if it can't be read (logged); the caller shows nothing then.</summary>
    public static FirewallSnapshot? Read()
    {
        try
        {
            dynamic policy = CreatePolicy();
            var active = (FirewallProfiles)((int)policy.CurrentProfileTypes & (int)FirewallProfiles.All);
            var enabled = FirewallProfiles.None;
            var blockAll = FirewallProfiles.None;
            var defaultAllow = FirewallProfiles.None;
            foreach (var profile in (FirewallProfiles[])[FirewallProfiles.Domain, FirewallProfiles.Private, FirewallProfiles.Public])
            {
                if ((active & profile) == 0)
                    continue;
                if ((bool)policy.FirewallEnabled[(int)profile])
                    enabled |= profile;
                if ((bool)policy.BlockAllInboundTraffic[(int)profile])
                    blockAll |= profile;
                if ((int)policy.DefaultInboundAction[(int)profile] == NET_FW_ACTION_ALLOW)
                    defaultAllow |= profile;
            }

            int modifyState = policy.LocalPolicyModifyState;
            if (modifyState == NET_FW_MODIFY_STATE_INBOUND_BLOCKED)
                blockAll |= active & enabled; // "Block all incoming connections" by policy

            var rules = new List<FirewallRule>();
            foreach (dynamic rule in (IEnumerable)policy.Rules)
                rules.Add(ToRule(rule));

            return new FirewallSnapshot(active, enabled, blockAll, defaultAllow, modifyState == NET_FW_MODIFY_STATE_GP_OVERRIDE, rules);
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't read the Windows Firewall settings: {ex.Message}");
            return null;
        }
    }

    /// <summary>Reads the firewall and evaluates it for this exe. <see cref="FirewallVerdict.Unknown"/> if it can't be read.</summary>
    public static FirewallResult Check(FirewallProtocol protocol, int port)
    {
        var snapshot = Read();
        var exe = Environment.ProcessPath;
        if (snapshot is null || exe is null)
            return new FirewallResult(FirewallVerdict.Unknown, FirewallProfiles.None, protocol, port);

        var result = Evaluate(snapshot, exe, protocol, port);
        Log.Info($"Firewall check ({ProtocolName(protocol)} {port}, active networks: {snapshot.Active}): {result.Verdict}" +
                 (result.IsProblem ? $" on {result.Profiles}." : "."));
        return result;
    }

    /// <summary>
    /// The elevated side of Fix (this exe started with <see cref="FixArgument"/> and admin rights): narrows the
    /// block rules for this exe to public networks only and adds <see cref="RuleName"/> as an allow rule for this
    /// exe and port on domain and private networks. Returns the process exit code: 0 on success.
    /// </summary>
    public static int ApplyFix(FirewallProtocol protocol, int port)
    {
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
            dynamic policy = CreatePolicy();
            dynamic rules = policy.Rules;
            var name = RuleName(protocol, port);
            var ours = 0;

            foreach (dynamic rule in (IEnumerable)rules)
            {
                if ((string?)rule.Name == name)
                {
                    ours++;
                    continue;
                }

                if (NarrowBlockRule(ToRule(rule), exe, protocol, port) is not { } keep)
                    continue;

                if (keep == FirewallProfiles.None)
                    rule.Enabled = false;
                else
                    rule.Profiles = (int)keep;
            }

            for (var i = 0; i < ours; i++)
                rules.Remove(name); // an earlier Fix, maybe for another port: replaced below

            dynamic allow = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true)!)!;
            allow.Name = name;
            allow.Description = "Lets other computers reach Edgehop (mouse and keyboard sharing). Added by Edgehop's firewall Fix.";
            allow.Grouping = "Edgehop";
            allow.ApplicationName = exe;
            allow.Protocol = (int)protocol; // before LocalPorts: ports need a protocol
            allow.LocalPorts = port.ToString(CultureInfo.InvariantCulture);
            allow.Direction = NET_FW_RULE_DIR_IN;
            allow.Action = NET_FW_ACTION_ALLOW;
            allow.Profiles = (int)FirewallResult.FixableProfiles;
            allow.Enabled = true;
            rules.Add(allow);
            return 0;
        }
        catch (Exception)
        {
            return 1; // the caller logs it and checks again
        }
    }

    private static object CreatePolicy() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;

    private static FirewallRule ToRule(dynamic rule)
    {
        string? program = rule.ApplicationName;
        string? service = rule.serviceName;
        string? owner = rule.LocalUserOwner;         // INetFwRule3 (Windows 8 and later)
        string? package = rule.LocalAppPackageId;
        return new FirewallRule(
            (string?)rule.Name ?? "",
            string.IsNullOrWhiteSpace(program) ? null : program,
            (int)rule.Direction == NET_FW_RULE_DIR_IN,
            (int)rule.Action != NET_FW_ACTION_BLOCK,
            (bool)rule.Enabled,
            (FirewallProfiles)((int)rule.Profiles & (int)FirewallProfiles.All),
            (int)rule.Protocol,
            (string?)rule.LocalPorts,
            string.IsNullOrWhiteSpace(service) ? null : service,
            ForStoreApp: !string.IsNullOrWhiteSpace(owner) || !string.IsNullOrWhiteSpace(package));
    }
}
