using PodBridge.Core.Ble;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace PodBridge.App.Platform;

/// <summary>Listens for Apple BLE advertisements. No pairing, no admin, unpackaged-app friendly.
/// Events fire on a thread-pool thread.</summary>
internal sealed class BleScanner : IDisposable
{
    private BluetoothLEAdvertisementWatcher _watcher;
    private readonly bool _appleOnly;
    private volatile bool _wanted;

    private long _delivered, _apple, _parsed;

    public event Action<AirPodsStatus>? Advertisement;

    /// <summary>Raised when scanning stops unexpectedly, with a human explanation.</summary>
    public event Action<string>? Failed;

    /// <summary>Raised whenever Windows stops the watcher while we still want it running, even
    /// "cleanly" (0.4.10 field log: scanning had stopped with no error, so nothing restarted it
    /// and lid cards and ear detection went quiet).</summary>
    public event Action<string>? StoppedUnexpectedly;

    /// <param name="appleOnly">
    /// Ask Windows to deliver only advertisements carrying Apple manufacturer data, instead of every
    /// Bluetooth device nearby. Less work in busy places; can be turned off (config
    /// "BluetoothFilter") if an adapter turns out to deliver fewer AirPods adverts with it.
    /// </param>
    public BleScanner(bool appleOnly)
    {
        _appleOnly = appleOnly;
        _watcher = CreateWatcher();
    }

    private BluetoothLEAdvertisementWatcher CreateWatcher()
    {
        var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
        if (_appleOnly)
            w.AdvertisementFilter.Advertisement.ManufacturerData.Add(
                new BluetoothLEManufacturerData { CompanyId = ProximityPairingParser.AppleCompanyId });
        w.Received += OnReceived;
        w.Stopped += (_, e) =>
        {
            if (!_wanted) return;
            StoppedUnexpectedly?.Invoke(e.Error.ToString());
            if (e.Error == BluetoothError.Success) return;
            Failed?.Invoke(e.Error switch
            {
                BluetoothError.RadioNotAvailable => "Bluetooth is off or missing.",
                BluetoothError.DisabledByPolicy => "Bluetooth scanning is disabled by your organisation's policy.",
                BluetoothError.DisabledByUser => "Bluetooth access is turned off in Windows privacy settings.",
                _ => $"Bluetooth scanning stopped ({e.Error}).",
            });
        };
        return w;
    }

    public bool AppleOnly => _appleOnly;

    /// <summary>Counters since start: everything delivered, Apple data, parsed AirPods status adverts.</summary>
    public (long Delivered, long Apple, long Parsed) Counts =>
        (Interlocked.Read(ref _delivered), Interlocked.Read(ref _apple), Interlocked.Read(ref _parsed));

    public void Start() { _wanted = true; _watcher.Start(); }
    public void Stop() { _wanted = false; _watcher.Stop(); }
    public bool IsRunning => _watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started;

    /// <summary>Should be running but isn't.</summary>
    public bool NeedsRestart => _wanted && !IsRunning;

    /// <summary>Starts scanning again; uses a fresh watcher if Windows won't restart the old one.</summary>
    public void Restart()
    {
        try { _watcher.Start(); }
        catch (Exception)
        {
            _watcher.Received -= OnReceived;
            _watcher = CreateWatcher();
            _watcher.Start();
        }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        Interlocked.Increment(ref _delivered);
        foreach (var md in e.Advertisement.ManufacturerData)
        {
            if (md.CompanyId != ProximityPairingParser.AppleCompanyId) continue;
            Interlocked.Increment(ref _apple);
            var bytes = new byte[md.Data.Length];
            using (var reader = DataReader.FromBuffer(md.Data)) reader.ReadBytes(bytes);
            var status = ProximityPairingParser.TryParse(bytes, e.RawSignalStrengthInDBm, e.Timestamp);
            if (status is null) continue;
            Interlocked.Increment(ref _parsed);
            Advertisement?.Invoke(status);
        }
    }

    public void Dispose()
    {
        _wanted = false;
        _watcher.Received -= OnReceived;
        if (IsRunning) _watcher.Stop();
    }
}
