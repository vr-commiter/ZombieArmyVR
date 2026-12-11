using System;
using System.IO;
using System.Threading;
using TrueGearSDK;

namespace ZombieArmyVR_TrueGear;

/// <summary>Uses the selected original SDK directly. It does not queue gameplay events.</summary>
internal sealed class Feedback : IDisposable
{
    private readonly Action<string> _log;
    private readonly object _lifecycle = new();
    private TrueGearPlayer? _player;
    private Timer? _statusTimer;
    private bool _started;
    private volatile bool _disposed;
    private volatile bool _ready;
    private int _probeRunning;
    private int _reportedSkip;
    private long _attempts;
    private long _normalReturns;
    private long _skipped;
    private long _lastErrorTick = long.MinValue;

    internal bool LogEvents { get; set; }
    internal long SubmissionAttempts => Interlocked.Read(ref _attempts);
    internal long SdkNormalReturns => Interlocked.Read(ref _normalReturns);
    internal long SkippedBeforeReady => Interlocked.Read(ref _skipped);

    internal Feedback(Action<string> log) => _log = log ?? (_ => { });

    internal void Start()
    {
        TrueGearPlayer created;
        try
        {
            lock (_lifecycle)
            {
                if (_started || _disposed) return;
                _started = true;
                created = new TrueGearPlayer("2058030", "Zombie Army VR");
                // The original SDK enumerates these keys on the registration callback.
                // Finish key registration before any SDK receive thread can run.
                created.PreSeekEffect("DirectionalDamage");
                _player = created;
            }
            ThreadPool.QueueUserWorkItem(_ => Initialize(created));
        }
        catch (Exception error) { ReportError("startup-scheduling", error); }
    }

    private void Initialize(TrueGearPlayer created)
    {
        if (_disposed) return;
        try
        {
            // This SDK makes a synchronous Connect call. Never run it on Unity's thread.
            created.Start();
            if (_disposed) return;
            ProbeStatus(null);
            lock (_lifecycle)
            {
                if (!_disposed)
                    _statusTimer = new Timer(ProbeStatus, null, 5000, 5000);
            }
            if (!_ready && !_disposed)
                SafeLog("[TrueGear SDK] client unavailable; gameplay events are skipped. Start the client before the game. This SDK does not implement automatic reconnection.");
        }
        catch (Exception error) { ReportError("startup", error); }
    }

    private void ProbeStatus(object? unused)
    {
        if (_disposed || Interlocked.CompareExchange(ref _probeRunning, 1, 0) != 0) return;
        try
        {
            // GetStatus is a synchronous websocket ping, potentially waiting five seconds.
            bool connected = _player != null && _player.GetStatus();
            bool changed;
            lock (_lifecycle)
            {
                if (_disposed) return;
                changed = _ready != connected;
                _ready = connected;
            }
            if (changed)
            {
                if (connected) Interlocked.Exchange(ref _reportedSkip, 0);
                SafeLog(connected
                    ? "[TrueGear SDK] socket ready; App resources and hardware delivery remain unverified."
                    : "[TrueGear SDK] socket unavailable; gameplay events will be skipped without replay.");
            }
        }
        catch (Exception error)
        {
            lock (_lifecycle) { _ready = false; }
            ReportError("status", error);
        }
        finally { Interlocked.Exchange(ref _probeRunning, 0); }
    }

    private TrueGearPlayer? ReadyPlayer(string name)
    {
        if (_disposed || string.IsNullOrWhiteSpace(name)) return null;
        var player = _player;
        if (_ready && player != null) return player;
        long skipped = Interlocked.Increment(ref _skipped);
        if (LogEvents || Interlocked.Exchange(ref _reportedSkip, 1) == 0)
            SafeLog("[TrueGear skipped-before-ready] event=" + name + " skipped=" + skipped + "; no playback request queued");
        return null;
    }

    internal void Play(string name)
    {
        var player = ReadyPlayer(name);
        if (player == null) return;
        Submit(player, name, null, "named");
    }

    internal void Damage(float? angle)
    {
        var player = ReadyPlayer("PlayerDamage");
        if (player == null) return;
        string name = "PlayerDamage";
        string route = "named-unknown-direction";
        EffectObject? content = null;
        if (angle.HasValue && float.IsFinite(angle.Value))
        {
            route = "named-template-missing";
            try
            {
                var template = player.FindEffectByUuid("DirectionalDamage");
                if (template != null)
                {
                    content = TransformDirection(template, angle.Value);
                    name = "DirectionalDamage";
                    route = "content-camera-bearing";
                }
            }
            catch (Exception error)
            {
                // Preparation has not submitted anything. One neutral named request is safe.
                route = "named-template-invalid";
                ReportError("direction-template", error);
            }
        }
        Submit(player, name, content, route);
    }

    private void Submit(TrueGearPlayer player, string name, EffectObject? content, string route)
    {
        if (_disposed) return;
        Interlocked.Increment(ref _attempts);
        try
        {
            if (content == null) player.SendPlay(name);
            else player.SendPlayEffectByContent(content);
            // The original SDK swallows transport errors. Normal return is not success/receipt.
            Interlocked.Increment(ref _normalReturns);
        }
        catch (Exception error)
        {
            // Never retry a possibly transmitted request, especially a content request.
            ReportError("submission", error);
        }
    }

    internal static EffectObject TransformDirection(EffectObject template, float angle)
    {
        if (template == null || template.trackList == null || template.trackList.Length == 0)
            throw new InvalidDataException("Directional template requires tracks.");
        if (template.keep || template.name != "DirectionalDamage" || template.uuid != template.name)
            throw new InvalidDataException("Directional template must be the finite DirectionalDamage resource.");
        if (!float.IsFinite(angle)) throw new ArgumentOutOfRangeException(nameof(angle));
        int steps = DirectionMath.Sector(angle);
        var result = new EffectObject
        {
            name = template.name, uuid = template.uuid, keep = template.keep,
            trackList = new TrackObject[template.trackList.Length]
        };
        for (int n = 0; n < template.trackList.Length; n++)
        {
            var source = template.trackList[n];
            if (source == null || source.index == null || source.index.Length == 0 || source.start_time < 0 || source.end_time - (long)source.start_time < 70)
                throw new InvalidDataException("Directional template contains an invalid/short track.");
            if (source.action_type != ActionType.Shake && source.action_type != ActionType.Electrical)
                throw new InvalidDataException("Unsupported directional action.");
            var track = new TrackObject
            {
                action_type = source.action_type, once = source.once, stopName = source.stopName,
                interval = source.interval, start_time = source.start_time, end_time = source.end_time,
                start_intensity = source.start_intensity, end_intensity = source.end_intensity,
                intensity_mode = source.intensity_mode, index = (int[])source.index.Clone()
            };
            if (source.action_type == ActionType.Electrical)
            {
                if (source.intensity_mode != IntensityMode.Const)
                    throw new InvalidDataException("Electrical direction tracks require Const.");
                foreach (int point in source.index)
                    if (point != 0 && point != 100) throw new InvalidDataException("Invalid Electrical channel.");
                // Electrical only has left/right channels. Front and back share both channels.
                track.index = steps == 0 || steps == 4 ? new[] {0, 100} : steps < 4 ? new[] {0} : new[] {100};
            }
            else
            {
                for (int i = 0; i < track.index.Length; i++)
                    track.index[i] = DirectionMath.RotateShakeIndex(track.index[i], steps);
                Array.Sort(track.index);
            }
            result.trackList[n] = track;
        }
        return result;
    }

    internal void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _ready = false;
            _statusTimer?.Dispose();
            _statusTimer = null;
        }
        SafeLog("[TrueGear SDK] stopped Mod submissions/status probes; attempts=" + SubmissionAttempts
            + " sdk-normal-returns=" + SdkNormalReturns + " skipped-before-ready=" + SkippedBeforeReady
            + ". Original SDK has no public shutdown API; its socket ends with the game process.");
    }

    void IDisposable.Dispose() => Dispose();

    private void SafeLog(string message)
    {
        try { _log(message); }
        catch { /* A logger must never change an SDK request or the game's callback. */ }
    }

    private void ReportError(string context, Exception error)
    {
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastErrorTick);
        if (previous != long.MinValue && now - previous < 15000) return;
        Interlocked.Exchange(ref _lastErrorTick, now);
        SafeLog("[TrueGear SDK error] " + context + ": " + error.GetType().Name + ": " + error.Message);
    }
}
