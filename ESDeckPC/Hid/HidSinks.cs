using System.Collections.Generic;

/// <summary>
/// Anything a PC -> ESP feature report can be written to: one ESDeck
/// (HidReceiver), or a group of them (HidFanout / HidSwitch below). The
/// senders (Monitor, Media, Canvas) only need this, so with several ESDecks
/// on one PC they don't care which or how many devices they feed.
/// </summary>
public interface IHidSink
{
    /// <summary>report[0] = report ID (0x00). true if it went out.</summary>
    bool WriteReport(byte[] report);
}

/// <summary>
/// The ESDecks currently subscribed to one stream (Monitor data, Media):
/// a write goes to every member. Members come and go from the UI thread
/// while the senders write from their own threads, hence the lock.
/// </summary>
public sealed class HidFanout : IHidSink
{
    private readonly object _lock = new object();
    private readonly List<HidReceiver> _members = new List<HidReceiver>();

    /// <summary>true if it wasn't a member yet.</summary>
    public bool Add(HidReceiver r)
    {
        lock (_lock)
        {
            if (r == null || _members.Contains(r)) return false;
            _members.Add(r);
            return true;
        }
    }

    /// <summary>true if it was a member.</summary>
    public bool Remove(HidReceiver r)
    {
        lock (_lock) return _members.Remove(r);
    }

    public bool Contains(HidReceiver r)
    {
        lock (_lock) return _members.Contains(r);
    }

    public int Count
    {
        get { lock (_lock) return _members.Count; }
    }

    /// <summary>Writes to every member; true if at least one took it
    /// (false with no members).</summary>
    public bool WriteReport(byte[] report)
    {
        HidReceiver[] snapshot;
        lock (_lock) snapshot = _members.ToArray();
        bool any = false;
        foreach (var r in snapshot)
            any |= r.WriteReport(report);
        return any;
    }
}

/// <summary>
/// One ESDeck at a time, switchable: Canvas renders for a single device
/// (one WebView2), whichever entered Canvas mode first. Target = null
/// drops writes.
/// </summary>
public sealed class HidSwitch : IHidSink
{
    private volatile HidReceiver _target;

    public HidReceiver Target
    {
        get => _target;
        set => _target = value;
    }

    public bool WriteReport(byte[] report)
    {
        var t = _target;
        return t != null && t.WriteReport(report);
    }
}
