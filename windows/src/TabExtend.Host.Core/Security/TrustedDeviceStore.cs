using System.Collections.Concurrent;
using System.Text.Json;
using TabExtend.Protocol;

namespace TabExtend.Host.Core.Security;

public sealed record TrustedDeviceRecord(
    string DeviceId,
    string DeviceName,
    string DeviceModel,
    string AuthToken,
    DateTimeOffset PairedUtc,
    DateTimeOffset LastSeenUtc);

public sealed class TrustedDeviceStore
{
    private readonly string _filePath;
    private readonly Lock _ioLock = new();
    private readonly ConcurrentDictionary<string, TrustedDeviceRecord> _devices = new(StringComparer.Ordinal);

    public TrustedDeviceStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _filePath = Path.Combine(dataDirectory, "trusted_devices.json");
        Load();
    }

    public IReadOnlyCollection<TrustedDeviceRecord> GetAll() => _devices.Values.ToArray();

    public bool TryGet(string deviceId, out TrustedDeviceRecord? record) =>
        _devices.TryGetValue(deviceId, out record);

    public TrustedDeviceRecord AddOrUpdate(string deviceId, string deviceName, string deviceModel)
    {
        string token = Convert.ToBase64String(CryptoHelper.GenerateRandomBytes(32));
        var now = DateTimeOffset.UtcNow;
        var record = new TrustedDeviceRecord(deviceId, deviceName, deviceModel, token, now, now);
        _devices[deviceId] = record;
        Save();
        return record;
    }

    public void TouchLastSeen(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var existing))
        {
            _devices[deviceId] = existing with { LastSeenUtc = DateTimeOffset.UtcNow };
            Save();
        }
    }

    public bool Revoke(string deviceId)
    {
        bool removed = _devices.TryRemove(deviceId, out _);
        if (removed)
            Save();
        return removed;
    }

    public bool VerifyAuthResponse(string deviceId, string nonceBase64, string hmacBase64)
    {
        if (!_devices.TryGetValue(deviceId, out var record))
            return false;

        bool valid = CryptoHelper.VerifyHmacSha256Base64(record.AuthToken, nonceBase64, hmacBase64);
        if (valid)
            TouchLastSeen(deviceId);
        return valid;
    }

    private void Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_filePath))
                return;
            try
            {
                string json = File.ReadAllText(_filePath);
                var items = JsonSerializer.Deserialize<List<TrustedDeviceRecord>>(json, ControlFraming.JsonOptions);
                if (items is null) return;
                foreach (var item in items)
                    _devices[item.DeviceId] = item;
            }
            catch
            {
                // Keep empty store if file was corrupted.
            }
        }
    }

    private void Save()
    {
        lock (_ioLock)
        {
            string tempPath = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(_devices.Values.ToArray(), new JsonSerializerOptions(ControlFraming.JsonOptions)
            {
                WriteIndented = true
            });
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
    }
}
