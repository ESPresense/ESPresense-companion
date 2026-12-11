using System.Collections.Concurrent;
using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Utils;

namespace ESPresense.Services
{
    public class DeviceSettingsStore(IMqttCoordinator mqtt, State state) : BackgroundService
    {
        private readonly ConcurrentDictionary<string, DeviceSettings> _storeById = new();
        private readonly ConcurrentDictionary<string, DeviceSettings> _storeByAlias = new();

        // What Patch published per settings key that has not come back over MQTT yet, oldest first. The cache above
        // only changes when the retained message comes back, so without this a second Patch before that echo would
        // merge from the stale cache and quietly undo the first.
        private readonly Dictionary<string, List<(string payload, DeviceSettings settings)>> _unconfirmed = new();
        private readonly SemaphoreSlim _patchLock = new(1, 1);

        public virtual DeviceSettings? Get(string id)
        {
            _storeById.TryGetValue(id, out var dsId);
            _storeByAlias.TryGetValue(id, out var dsAlias);
            return dsId ?? dsAlias;
        }

        /// <summary>
        /// Raised with the device ids a settings change made dead: the alias a device used to have, and the raw
        /// settings key once it has an alias (nodes report the alias from then on).
        /// </summary>
        public event Func<IReadOnlyList<string>, Task>? DeviceIdsRetiredAsync;

        /// <summary>
        /// True when <paramref name="id"/> is a settings key that now has a different alias, and no other settings
        /// entry uses it as its alias. Nodes no longer report a device under such an id.
        /// </summary>
        public virtual bool IsRetired(string id)
        {
            return _storeById.TryGetValue(id, out var ds) && ds.Id != null && ds.Id != id && !_storeByAlias.ContainsKey(id);
        }

        private bool IsClaimed(string id)
        {
            if (_storeByAlias.ContainsKey(id)) return true;
            return _storeById.TryGetValue(id, out var ds) && (ds.Id == null || ds.Id == id);
        }

        public virtual async Task Set(string id, DeviceSettings ds)
        {
            var existing = Get(id);

            // If we found an existing entry and the id being written to is different from the OriginalId,
            // then 'id' is an alias and we should reject writes to aliases to prevent duplicate entries
            if (existing?.OriginalId != null && existing.OriginalId != id)
            {
                throw new InvalidOperationException($"Cannot write to alias '{id}'. Please write to the original ID '{existing.OriginalId}' instead.");
            }

            ds.OriginalId = null; // Clear OriginalId before storing/publishing
            await mqtt.EnqueueAsync(MqttTopics.DeviceSettings(id), MqttPayloads.DeviceSettings(ds), true);
        }

        /// <summary>
        /// Read-modify-write of one device's settings: <paramref name="change"/> gets the current settings (including
        /// earlier patches still waiting for their MQTT echo) and returns the settings to publish via <see cref="Set"/>,
        /// or null to publish nothing. It must return a new object, not modify the one it is given. Patches are
        /// serialized, so each one sees the last.
        /// </summary>
        public virtual async Task<DeviceSettings?> Patch(string id, Func<DeviceSettings?, DeviceSettings?> change)
        {
            await _patchLock.WaitAsync();
            try
            {
                DeviceSettings? current;
                lock (_unconfirmed)
                    current = _unconfirmed.TryGetValue(id, out var pending) && pending.Count > 0 ? pending[^1].settings : Get(id);

                var next = change(current);
                if (next == null) return null;

                // Recorded before publishing: the echo can arrive before Set returns.
                next.OriginalId = null;
                var entry = (Payload(next), next);
                lock (_unconfirmed)
                {
                    if (!_unconfirmed.TryGetValue(id, out var list)) _unconfirmed[id] = list = new();
                    list.Add(entry);
                }

                var readOnlyBefore = mqtt.IsReadOnly;
                try
                {
                    await Set(id, next);
                }
                catch
                {
                    Forget(id, entry);
                    throw;
                }

                // In read-only mode Set only logged it: no echo will come, so it must not be the next base. Checked on
                // both sides because a config reload can switch the mode mid-publish; erring towards forgetting only
                // falls back to merging from the cache.
                if (readOnlyBefore || mqtt.IsReadOnly) Forget(id, entry);

                return next;
            }
            finally
            {
                _patchLock.Release();
            }
        }

        private void Forget(string id, (string payload, DeviceSettings settings) entry)
        {
            lock (_unconfirmed)
                if (_unconfirmed.TryGetValue(id, out var list) && list.Remove(entry) && list.Count == 0)
                    _unconfirmed.Remove(id);
        }

        private void Confirm(string id, DeviceSettings received)
        {
            lock (_unconfirmed)
            {
                if (!_unconfirmed.TryGetValue(id, out var list)) return;
                var payload = Payload(received);
                var i = list.FindIndex(p => p.payload == payload);
                if (i >= 0) list.RemoveRange(0, i + 1); // ours came back: it and anything older are settled
                else list.Clear(); // someone else wrote (device page, REST): theirs is the new base
                if (list.Count == 0) _unconfirmed.Remove(id);
            }
        }

        private static string Payload(DeviceSettings s) => MqttPayloads.DeviceSettings(new DeviceSettings
        {
            Id = s.Id, Name = s.Name, RefRssi = s.RefRssi, X = s.X, Y = s.Y, Z = s.Z
        });

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            mqtt.DeviceConfigReceivedAsync += async arg =>
            {
                // If this device previously advertised a different alias, drop that alias entry (only while it
                // still points at the previous settings object, so an alias taken over by another device is
                // left alone). Otherwise Get(oldAlias) keeps resolving here and Set(oldAlias) keeps throwing
                // "Cannot write to alias".
                _storeById.TryGetValue(arg.DeviceId, out var previous);
                var droppedAlias = previous?.Id != null && previous.Id != arg.Payload.Id
                    && _storeByAlias.TryRemove(new KeyValuePair<string, DeviceSettings>(previous.Id, previous));

                // Under the lock Patch picks its base with, so it never sees the new settings while the pending
                // patches they supersede are still there.
                lock (_unconfirmed)
                {
                    _storeById.AddOrUpdate(arg.DeviceId, _ => arg.Payload, (_, _) => arg.Payload);
                    if (arg.Payload.Id != null) _storeByAlias.AddOrUpdate(arg.Payload.Id, _ => arg.Payload, (_, _) => arg.Payload);
                    Confirm(arg.DeviceId, arg.Payload);
                }
                ApplyToDevice(arg.DeviceId, arg.Payload);

                // Nodes now report this device under its new id, so the old alias and the raw key are dead and
                // their Home Assistant entities would linger forever.
                if (previous?.Id == arg.Payload.Id) return;
                var retired = new List<string>();
                if (droppedAlias)
                {
                    // Another key may still use the alias even though this one wrote the map last; point the alias
                    // back at it instead of retiring it.
                    var other = _storeById.Values.FirstOrDefault(ds => ds.Id == previous!.Id);
                    if (other != null) _storeByAlias.TryAdd(previous!.Id!, other);
                    else if (!IsClaimed(previous!.Id!)) retired.Add(previous.Id!);
                }
                if (IsRetired(arg.DeviceId)) retired.Add(arg.DeviceId);
                if (retired.Count > 0 && DeviceIdsRetiredAsync != null) await DeviceIdsRetiredAsync(retired);
            };

            await Task.Delay(-1, stoppingToken);
        }

        public void ApplyToDevice(string deviceId, DeviceSettings settings)
        {
            if (!state.Devices.TryGetValue(deviceId, out var device))
            {
                if (settings.Id != null && state.Devices.TryGetValue(settings.Id, out var aliasDevice))
                {
                    device = aliasDevice;
                }
                else
                {
                    return;
                }
            }

            DeviceEnricher.ApplySettings(device, settings);

            var anchor = BuildAnchor(settings);
            device.SetAnchor(anchor);
            if (anchor != null)
            {
                device.Check = true;
            }
        }

        private DeviceAnchor? BuildAnchor(DeviceSettings settings)
        {
            if (!settings.HasAnchor)
                return null;

            if (!settings.X.HasValue || !settings.Y.HasValue || !settings.Z.HasValue)
                return null;

            // Validate coordinates are not NaN or Infinity
            if (double.IsNaN(settings.X.Value) || double.IsInfinity(settings.X.Value) ||
                double.IsNaN(settings.Y.Value) || double.IsInfinity(settings.Y.Value) ||
                double.IsNaN(settings.Z.Value) || double.IsInfinity(settings.Z.Value))
                return null;

            var location = new MathNet.Spatial.Euclidean.Point3D(settings.X.Value, settings.Y.Value, settings.Z.Value);
            var (floor, room) = SpatialUtils.FindFloorAndRoom(location, state.Floors.Values);
            return new DeviceAnchor(location, floor, room);
        }
    }
}
