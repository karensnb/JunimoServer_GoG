// Tests the GOG connection step by step, without opening the game. Used by gog-doctor.
// Usage: gog-probe nat | host | join CODE
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using Galaxy.Api;

const string ClientId = "48767653913349277"; // same as the game
const string ClientSecret = "58be5c2e55d7f535cf8c4b6bbc09d185de90b152c8c42703cc13502465f0d04a";

string mode = args.Length > 0 ? args[0] : "host";
string code = mode == "join" ? args[1] : null;
string Opt(string name, string dflt)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 ? args[i + 1] : dflt;
}
int seconds = int.Parse(Opt("--seconds", "60"));

void Log(string m) => Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] {m}");
IListenerRegistrar Reg() => GalaxyInstance.ListenerRegistrar();
IUser User() => GalaxyInstance.User();
IMatchmaking Mm() => GalaxyInstance.Matchmaking();
INetworking Net() => GalaxyInstance.Networking();
void Pump() => GalaxyInstance.ProcessData();

GalaxyID lobby = null,
    self = null;
string failure = null;
bool loggedOn = false;
var greeted = new HashSet<ulong>();
int received = 0;

var storage = Path.Combine(Path.GetTempPath(), "gog-probe-" + Environment.ProcessId);
Directory.CreateDirectory(storage);
var init = new InitParams(ClientId, ClientSecret, ".", ".", true, storage);
GalaxyInstance.Init(init);
Log($"STAGE init OK (mode={mode})");

var auth = new Auth(
    () => Log("STAGE auth OK"),
    r =>
    {
        failure = "auth: " + r;
    },
    () => Log("auth LOST")
);
Reg().Register(GalaxyTypeAwareListenerAuth.GetListenerType(), auth);
var op = new Op(s =>
{
    Log($"operational state = {s} (1=signed in, 2=logged on)");
    if ((s & 2) != 0)
    {
        loggedOn = true;
    }
});
Reg().Register(GalaxyTypeAwareListenerOperationalStateChange.GetListenerType(), op);
var created = new Created(
    (id, r) =>
    {
        Log($"lobby created: {r}");
        if (r != LobbyCreateResult.LOBBY_CREATE_RESULT_SUCCESS)
        {
            failure = "create lobby: " + r;
        }
    }
);
Reg().Register(GalaxyTypeAwareListenerLobbyCreated.GetListenerType(), created);
var entered = new Entered(
    (id, r) =>
    {
        Log($"lobby entered: {r}");
        if (r != LobbyEnterResult.LOBBY_ENTER_RESULT_SUCCESS)
        {
            failure = "enter lobby: " + r;
            return;
        }
        lobby = id;
    }
);
Reg().Register(GalaxyTypeAwareListenerLobbyEntered.GetListenerType(), entered);
var left = new Left(
    (id, r) =>
    {
        Log($"lobby LEFT: {r}");
        lobby = null;
    }
);
Reg().Register(GalaxyTypeAwareListenerLobbyLeft.GetListenerType(), left);
var member = new Member((l, m, c) => Log($"member {Tail(m)} {c}"));
Reg().Register(GalaxyTypeAwareListenerLobbyMemberState.GetListenerType(), member);
var other = new Other(() => Log("OTHER SESSION STARTED for this same account"));
Reg().Register(GalaxyTypeAwareListenerOtherSessionStart.GetListenerType(), other);
var gsc = new Gsc(s => Log("GOG services: " + s));
Reg().Register(GalaxyTypeAwareListenerGogServicesConnectionState.GetListenerType(), gsc);

User().SignInGalaxy(true);

bool Wait(string stage, Func<bool> done, int timeout)
{
    var end = DateTime.UtcNow.AddSeconds(timeout);
    while (DateTime.UtcNow < end)
    {
        Pump();
        if (failure != null)
        {
            Log($"STAGE {stage} FAILED: {failure}");
            return false;
        }
        if (done())
        {
            Log($"STAGE {stage} OK");
            return true;
        }
        Thread.Sleep(20);
    }
    Log($"STAGE {stage} TIMEOUT after {timeout}s");
    return false;
}

int attempts = int.Parse(Opt("--attempts", "1"));
for (int a = 1; !Wait("logged-on", () => loggedOn, 45); a++)
{
    if (a >= attempts)
    {
        return Finish(2);
    }

    failure = null;
    for (int i = 0; i < 500; i++)
    {
        Pump();
        Thread.Sleep(20);
    }
    Log($"sign-in attempt {a + 1}");
    try
    {
        User().SignOut();
    }
    catch (Exception ex)
    {
        Log("SignOut: " + ex.Message);
    }
    User().SignInGalaxy(true);
}
self = User().GetGalaxyID();
Log($"self = {self.GetIDType()} ...{Tail(self)}");

var nat = new Nat(t => Log("STAGE nat " + t), () => Log("STAGE nat detection FAILED"));
Reg().Register(GalaxyTypeAwareListenerNatTypeDetection.GetListenerType(), nat);
bool natDone = false;
nat.Done = () => natDone = true;
Net().RequestNatTypeDetection();
if (mode == "nat")
{
    Wait("nat", () => natDone, 30);
    return Finish(0);
}

if (mode == "host")
{
    Mm()
        .CreateLobby(
            LobbyType.LOBBY_TYPE_PUBLIC,
            8,
            true,
            LobbyTopologyType.LOBBY_TOPOLOGY_TYPE_STAR
        );
    if (!Wait("lobby", () => lobby != null, 45))
    {
        return Finish(3);
    }

    Mm().SetLobbyData(lobby, "protocolVersion", "gog-probe");
    Log("INVITE CODE G" + Base36.Encode(lobby.GetRealID()));
}
else
{
    var target = GalaxyID.FromRealID(
        GalaxyID.IDType.ID_TYPE_LOBBY,
        Base36.Decode(code.Substring(1))
    );
    try
    {
        Mm().JoinLobby(target);
    }
    catch (Exception ex)
    {
        Log("STAGE join FAILED: " + ex.Message);
        return Finish(4);
    }
    if (!Wait("join", () => lobby != null, 45))
    {
        return Finish(4);
    }

    Log(
        $"lobby protocolVersion = '{Mm().GetLobbyData(lobby, "protocolVersion")}', owner ...{Tail(Mm().GetLobbyOwner(lobby))}, members={Mm().GetNumLobbyMembers(lobby)}"
    );
}

var until = DateTime.UtcNow.AddSeconds(seconds);
var next = DateTime.UtcNow;
var buf = new byte[1300];
bool connReported = false;
while (DateTime.UtcNow < until)
{
    Pump();
    uint size = 0;
    var from = new GalaxyID();
    while (Net().ReadP2PPacket(buf, (uint)buf.Length, ref size, ref from))
    {
        received++;
        var text = Encoding.UTF8.GetString(buf, 0, (int)Math.Min(size, 60)).TrimEnd('.');
        if (received <= 5 || received % 25 == 0)
        {
            Log($"P2P recv #{received} {size}B from ...{Tail(from)}: {text}");
        }
    }
    if (DateTime.UtcNow >= next && lobby != null)
    {
        next = DateTime.UtcNow.AddSeconds(1);
        uint n = Mm().GetNumLobbyMembers(lobby);
        for (uint i = 0; i < n; i++)
        {
            var m = Mm().GetLobbyMemberByIndex(lobby, i);
            if (m == self)
            {
                continue;
            }
            // largest packet the game sends
            var payload = Encoding.UTF8.GetBytes($"ping from {mode}".PadRight(1100, '.'));
            bool ok = Net()
                .SendP2PPacket(m, payload, (uint)payload.Length, P2PSendType.P2P_SEND_RELIABLE);
            if (greeted.Add(m.ToUint64()))
            {
                Log($"P2P send to ...{Tail(m)}: accepted={ok}");
            }

            if (received > 0 && !connReported)
            {
                connReported = true;
                Log(
                    $"STAGE p2p OK type={Net().GetConnectionType(m)} ping={Net().GetPingWith(m)}ms"
                );
            }
        }
    }
    Thread.Sleep(10);
}
Log($"RESULT p2p packets received={received} peers={greeted.Count}");
if (lobby != null)
{
    Mm().LeaveLobby(lobby);
    for (int i = 0; i < 100; i++)
    {
        Pump();
        Thread.Sleep(10);
    }
}
return Finish(greeted.Count > 0 && received == 0 ? 5 : 0);

int Finish(int rc)
{
    Log("exit " + rc);
    Console.Out.Flush();
    Environment.Exit(rc);
    return rc;
}
static string Tail(GalaxyID id)
{
    var s = id.ToUint64().ToString();
    return s[^4..];
}

static class GameFiles
{
    // Loads the GOG files from the game folder.
    [ModuleInitializer]
    internal static void Register() =>
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = Path.Combine(
                Environment.GetEnvironmentVariable("GAME_DIR") ?? "/data/game",
                name.Name + ".dll"
            );
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
}

class Auth(Action ok, Action<IAuthListener.FailureReason> fail, Action lost) : IAuthListener
{
    public override void OnAuthSuccess() => ok();

    public override void OnAuthFailure(FailureReason r) => fail(r);

    public override void OnAuthLost() => lost();
}

class Op(Action<uint> f) : IOperationalStateChangeListener
{
    public override void OnOperationalStateChanged(uint s) => f(s);
}

class Created(Action<GalaxyID, LobbyCreateResult> f) : ILobbyCreatedListener
{
    public override void OnLobbyCreated(GalaxyID i, LobbyCreateResult r) => f(i, r);
}

class Entered(Action<GalaxyID, LobbyEnterResult> f) : ILobbyEnteredListener
{
    public override void OnLobbyEntered(GalaxyID i, LobbyEnterResult r) =>
        f(new GalaxyID(i.ToUint64()), r);
}

class Left(Action<GalaxyID, ILobbyLeftListener.LobbyLeaveReason> f) : ILobbyLeftListener
{
    public override void OnLobbyLeft(GalaxyID i, LobbyLeaveReason r) => f(i, r);
}

class Member(Action<GalaxyID, GalaxyID, LobbyMemberStateChange> f) : ILobbyMemberStateListener
{
    public override void OnLobbyMemberStateChanged(
        GalaxyID l,
        GalaxyID m,
        LobbyMemberStateChange c
    ) => f(l, m, c);
}

class Other(Action f) : IOtherSessionStartListener
{
    public override void OnOtherSessionStarted() => f();
}

class Gsc(Action<GogServicesConnectionState> f) : IGogServicesConnectionStateListener
{
    public override void OnConnectionStateChange(GogServicesConnectionState s) => f(s);
}

class Nat(Action<NatType> ok, Action fail) : INatTypeDetectionListener
{
    public Action Done;

    public override void OnNatTypeDetectionSuccess(NatType t)
    {
        ok(t);
        Done?.Invoke();
    }

    public override void OnNatTypeDetectionFailure()
    {
        fail();
        Done?.Invoke();
    }
}

static class Base36
{
    const string D = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public static string Encode(ulong v)
    {
        var s = "";
        do
        {
            s = D[(int)(v % 36)] + s;
            v /= 36;
        } while (v > 0);
        return s;
    }

    public static ulong Decode(string s)
    {
        ulong v = 0;
        foreach (var c in s.ToUpperInvariant())
        {
            v = v * 36 + (ulong)D.IndexOf(c);
        }
        return v;
    }
}
