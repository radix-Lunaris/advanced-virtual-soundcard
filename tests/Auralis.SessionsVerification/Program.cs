using Auralis.Core.Control;

// Read-only integration test: never changes a real session or endpoint volume,
// default device, routing, mute state, or ducking preference.
int pass = 0, fail = 0;
void Test(string name, Action body) { try { body(); Console.WriteLine($"PASS {name}"); pass++; } catch (Exception error) { Console.Error.WriteLine($"FAIL {name}: {error}"); fail++; } }
void Check(bool condition, string reason) { if (!condition) throw new Exception(reason); }
void Reject<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
var sessions = new WindowsAudioSessions();

Test("Non-finite and out-of-range volume fails before COM access", () =>
{
    foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.001f, 1.001f })
        Reject<ArgumentOutOfRangeException>(() => sessions.SetVolume("unused-endpoint", "unused-session", invalid));
});
Test("Missing session identity fails without touching host levels", () =>
{
    foreach (string empty in new[] { "", "  " })
    {
        Reject<ArgumentException>(() => sessions.SetVolume(empty, "unused-session", 0.5f));
        Reject<ArgumentException>(() => sessions.SetVolume("unused-endpoint", empty, 0.5f));
        Reject<ArgumentException>(() => sessions.SetMute(empty, "unused-session", false));
        Reject<ArgumentException>(() => sessions.SetMute("unused-endpoint", empty, false));
    }
});
Test("Three real MTA snapshots expose valid Windows endpoint and session metadata", () =>
{
    for (int round = 0; round < 3; round++)
    {
        var snapshot = Task.Run(sessions.ReadSnapshot).GetAwaiter().GetResult();
        Check(snapshot.CapturedAt != default, "Snapshot has no capture time");
        var endpointIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in snapshot.Endpoints)
        {
            Check(!string.IsNullOrWhiteSpace(endpoint.Name), "Missing endpoint name");
            // If Windows removes an endpoint during enumeration, the failure must be explicit.
            Check(!string.IsNullOrWhiteSpace(endpoint.Id) || !string.IsNullOrWhiteSpace(endpoint.Error), "Missing endpoint identity without error");
            if (endpoint.Id.Length != 0) Check(endpointIds.Add(endpoint.Id), "Duplicate endpoint identity");
            var sessionIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in endpoint.Sessions)
            {
                Check(session.EndpointId == endpoint.Id && session.EndpointName == endpoint.Name, "Session endpoint does not match its group");
                Check(!string.IsNullOrWhiteSpace(session.SessionInstanceId) && sessionIds.Add(session.SessionInstanceId), "Missing or duplicate session identity");
                Check(!string.IsNullOrWhiteSpace(session.DisplayName), "Missing application name");
                Check(float.IsFinite(session.Volume) && session.Volume is >= 0 and <= 1, "Invalid session volume");
                Check(session.Peak is null, "Default snapshot must not enable session metering");
            }
        }
        Check(snapshot.Sessions.Count == snapshot.Endpoints.Sum(x => x.Sessions.Count), "Flattened session count differs");
        Console.WriteLine($"  snapshot {round + 1}: {snapshot.Endpoints.Count} render endpoints, {snapshot.Sessions.Count} non-expired sessions, {snapshot.Endpoints.Count(x => x.Error is not null)} explicit endpoint errors");
    }
});
Test("Topology reads only the selected render endpoints", () =>
{
    var ids = sessions.ReadSnapshot().Endpoints.Where(e => e.Error is null).Take(1)
        .Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var selected = sessions.ReadSnapshot(ids);
    Check(selected.Endpoints.All(e => ids.Contains(e.Id)) && selected.Sessions.All(s => ids.Contains(s.EndpointId)),
        "The filtered snapshot leaked a different endpoint");
    Check(sessions.ReadSnapshot(new HashSet<string>()).Endpoints.Count == 0, "Empty selection must stay empty");
});
Test("Opt-in peak snapshots preserve session metadata and filter endpoint selection", () =>
{
    var snapshot = Task.Run(() => sessions.ReadSnapshot(null, includePeaks: true)).GetAwaiter().GetResult();
    Check(snapshot.CapturedAt != default, "Metered snapshot has no capture time");
    foreach (var endpoint in snapshot.Endpoints)
    foreach (var session in endpoint.Sessions)
    {
        Check(session.EndpointId == endpoint.Id && !string.IsNullOrWhiteSpace(session.SessionInstanceId), "Meter query lost session identity");
        Check(session.Peak is null || float.IsFinite(session.Peak.Value) && session.Peak is >= 0 and <= 1, "Invalid session peak");
    }
    var ids = snapshot.Endpoints.Where(e => e.Error is null).Take(1).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var selected = sessions.ReadSnapshot(ids, includePeaks: true);
    Check(selected.Endpoints.All(e => ids.Contains(e.Id)) && selected.Sessions.All(s => ids.Contains(s.EndpointId)), "Metered selection leaked an endpoint");
    Check(sessions.ReadSnapshot(new HashSet<string>(), includePeaks: true).Endpoints.Count == 0, "Empty metered selection must stay empty");
    Console.WriteLine($"  metered snapshot: {snapshot.Sessions.Count} sessions, {snapshot.Sessions.Count(s => s.Peak is not null)} readable peaks");
});
Test("Convenience enumeration returns value snapshots", () =>
{
    var snapshot = Task.Run(sessions.EnumerateSessions).GetAwaiter().GetResult();
    Check(snapshot.All(x => !string.IsNullOrWhiteSpace(x.SessionInstanceId) && float.IsFinite(x.Volume) && x.Volume is >= 0 and <= 1), "Invalid flattened session metadata");
});
Console.WriteLine($"{pass} passed, {fail} failed. Read-only; session write paths are not hardware-tested.");
return fail == 0 ? 0 : 1;
