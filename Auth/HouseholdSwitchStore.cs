using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// The switch requests and, from 1.0.5, the held plays, in memory only: a Jellyfin restart forgets
    /// them, and the phone's own timeout covers that. One request per TV device (SW4): a new one
    /// replaces the old. Each lasts <see cref="LifetimeSeconds"/> and is forgotten
    /// <see cref="KeptAfterExpirySeconds"/> after that (SW6), swept on every call, so the store
    /// holds at most one request per TV that was asked in the last two minutes.
    /// <para>
    /// Every change is one step under one lock, through <see cref="HouseholdSwitch"/>'s pure
    /// transitions, so two redeems at once can't both succeed.
    /// </para>
    /// </summary>
    internal sealed class HouseholdSwitchStore
    {
        internal const int LifetimeSeconds = 60;
        internal const int KeptAfterExpirySeconds = 60;

        /// <summary>The routes' store. Settable so <c>tests/cs/householdswitch</c> can give it a clock of its own.</summary>
        internal static HouseholdSwitchStore Shared { get; set; } = new(() => DateTime.UtcNow);

        private readonly Func<DateTime> _now;
        private readonly object SwitchRequestsLock = new();
        private readonly Dictionary<Guid, HouseholdSwitchRequest> _byId = new();
        private readonly Dictionary<string, Guid> _byDevice = new(StringComparer.Ordinal);

        internal HouseholdSwitchStore(Func<DateTime> now)
        {
            _now = now;
        }

        /// <summary>The store's clock (UTC).</summary>
        internal DateTime Now => _now();

        /// <summary>How many requests are held (for the harness).</summary>
        internal int Count
        {
            get
            {
                lock (SwitchRequestsLock)
                {
                    Purge(_now());
                    return _byId.Count;
                }
            }
        }

        /// <summary>Step 1: a new request for the TV on <paramref name="deviceId"/>, replacing any it had.</summary>
        internal HouseholdSwitchRequest Open(string sessionId, string deviceId, Guid tvUserId, Guid targetProfileId, string targetProfileName, Guid createdBy)
            => Add(deviceId, (id, expires) => new HouseholdSwitchRequest(
                id, sessionId, deviceId, tvUserId, targetProfileId, targetProfileName, createdBy,
                expires, HouseholdSwitchState.Sent, Redeemed: false));

        /// <summary>
        /// H1 (1.0.5): the TV on <paramref name="deviceId"/>, signed in as
        /// <paramref name="profileId"/>, holds a play until that profile's PIN is typed. It starts
        /// <c>WaitingForPin</c>, and replaces whatever request the TV had, of either kind.
        /// </summary>
        internal HouseholdSwitchRequest OpenHeldPlay(string sessionId, string deviceId, Guid profileId, string profileName, HeldPlayPinKind pinKind)
            => Add(deviceId, (id, expires) => new HouseholdSwitchRequest(
                id, sessionId, deviceId, profileId, profileId, profileName, profileId,
                expires, HouseholdSwitchState.WaitingForPin, Redeemed: false, HouseholdRequestKind.HeldPlay, pinKind));

        /// <summary>The request the TV on <paramref name="deviceId"/> has now, of either kind.</summary>
        internal HouseholdSwitchRequest? FindByDevice(string? deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return null;
            lock (SwitchRequestsLock)
            {
                Purge(_now());
                return _byDevice.TryGetValue(deviceId, out var id) && _byId.TryGetValue(id, out var request) ? request : null;
            }
        }

        private HouseholdSwitchRequest Add(string deviceId, Func<Guid, DateTime, HouseholdSwitchRequest> make)
        {
            ArgumentException.ThrowIfNullOrEmpty(deviceId);
            lock (SwitchRequestsLock)
            {
                var now = _now();
                Purge(now);
                if (_byDevice.TryGetValue(deviceId, out var replaced)) _byId.Remove(replaced);

                var request = make(Guid.NewGuid(), now.AddSeconds(LifetimeSeconds));
                _byId[request.Id] = request;
                _byDevice[deviceId] = request.Id;
                return request;
            }
        }

        internal HouseholdSwitchRequest? Find(Guid id)
        {
            lock (SwitchRequestsLock)
            {
                Purge(_now());
                return _byId.TryGetValue(id, out var request) ? request : null;
            }
        }

        /// <summary>Step 1's relay failed: no TV is waiting on this request (SW5).</summary>
        internal void Forget(Guid id)
        {
            lock (SwitchRequestsLock)
            {
                if (_byId.Remove(id, out var request)
                    && _byDevice.TryGetValue(request.DeviceId, out var current) && current == id)
                {
                    _byDevice.Remove(request.DeviceId);
                }
            }
        }

        internal HouseholdSwitchOutcome Report(Guid id, HouseholdSwitchState reported)
            => Change(id, (request, now) => HouseholdSwitch.AfterReport(request, reported, now));

        internal HouseholdSwitchOutcome CanTakePin(Guid id) => Change(id, HouseholdSwitch.PinCheck);

        internal HouseholdSwitchOutcome Approve(Guid id) => Change(id, HouseholdSwitch.AfterApproval);

        internal HouseholdSwitchOutcome Redeem(Guid id) => Change(id, HouseholdSwitch.AfterRedeem);

        private HouseholdSwitchOutcome Change(
            Guid id,
            Func<HouseholdSwitchRequest, DateTime, (HouseholdSwitchOutcome Outcome, HouseholdSwitchRequest Next)> step)
        {
            lock (SwitchRequestsLock)
            {
                var now = _now();
                Purge(now);
                if (!_byId.TryGetValue(id, out var current)) return HouseholdSwitchOutcome.NotFound;

                var (outcome, next) = step(current, now);
                _byId[id] = next;
                return outcome;
            }
        }

        /// <summary>Forgets requests that ran out more than <see cref="KeptAfterExpirySeconds"/> ago. Caller holds the lock.</summary>
        private void Purge(DateTime now)
        {
            var cutoff = now.AddSeconds(-KeptAfterExpirySeconds);
            foreach (var gone in _byId.Values.Where(r => r.ExpiresAt < cutoff).ToList())
            {
                _byId.Remove(gone.Id);
                if (_byDevice.TryGetValue(gone.DeviceId, out var current) && current == gone.Id)
                {
                    _byDevice.Remove(gone.DeviceId);
                }
            }
        }
    }
}
