using System.Diagnostics;
using System.Text.Json;
using BOOBS.Core;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using PmcInfo = SPTarkov.Server.Core.Models.Eft.Common.Tables.Info;

namespace BOOBS.Progression;

public interface ISessionLevelTracker
{
    int? GetCurrentPartyLevel();
}

/// <summary>
/// Lightweight pass-through <see cref="StaticRouter"/> (<c>TypePriority = 0</c>) observing solo and FIKA
/// raid lifecycle routes so <see cref="GetCurrentPartyLevel"/> snapshots the active human PMC party level
/// (mean rounded away from zero, excluding FIKA Headless host profiles) from <see cref="SaveServer.GetProfiles"/>.
/// </summary>
[Injectable(InjectionType.Singleton, TypePriority = BoobsConstants.SessionRouterPriority)]
public sealed class SessionLevelTracker : StaticRouter, ISessionLevelTracker
{
    public const string LocalRaidStartRoute = "/client/match/local/start";
    public const string LocalRaidEndRoute = "/client/match/local/end";
    public const string FikaRaidCreateRoute = "/fika/raid/create";
    public const string FikaRaidJoinRoute = "/fika/raid/join";
    public const string FikaRaidLeaveRoute = "/fika/raid/leave";
    public const string ClientGameStartRoute = "/client/game/start";

    private const int FikaHeadlessMemberCategoryBit = (int)MemberCategory.UnitTest;
    private const string FikaHeadlessUsernamePrefix = "headless_";

    private static readonly TimeSpan FikaSessionTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan SoloSessionTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan RecentGameStartWindow = TimeSpan.FromHours(6);

    private readonly TrackerState _state;
    private readonly Func<IReadOnlyDictionary<MongoId, SptProfile>?> _profilesProvider;
    private readonly ISptLogger<SessionLevelTracker> _logger;

    public SessionLevelTracker(
        JsonUtil jsonUtil,
        SaveServer saveServer,
        ISptLogger<SessionLevelTracker> logger)
        : this(
            jsonUtil,
            (saveServer ?? throw new ArgumentNullException(nameof(saveServer))).GetProfiles,
            logger,
            new TrackerState())
    {
    }

    internal SessionLevelTracker(
        JsonUtil jsonUtil,
        Func<IReadOnlyDictionary<MongoId, SptProfile>?> profilesProvider,
        ISptLogger<SessionLevelTracker> logger)
        : this(jsonUtil, profilesProvider, logger, new TrackerState())
    {
    }

    private SessionLevelTracker(
        JsonUtil jsonUtil,
        Func<IReadOnlyDictionary<MongoId, SptProfile>?> profilesProvider,
        ISptLogger<SessionLevelTracker> logger,
        TrackerState state)
        : base(
            jsonUtil ?? throw new ArgumentNullException(nameof(jsonUtil)),
            BuildRoutes(state, logger ?? throw new ArgumentNullException(nameof(logger))))
    {
        ArgumentNullException.ThrowIfNull(profilesProvider);

        _state = state;
        _profilesProvider = profilesProvider;
        _logger = logger;
    }

    public int? GetCurrentPartyLevel()
    {
        try
        {
            IReadOnlyDictionary<MongoId, SptProfile>? profiles = _profilesProvider();
            if (profiles == null || profiles.Count == 0)
            {
                return null;
            }

            return _state.ComputePartyLevel(profiles);
        }
        catch (Exception ex)
        {
            _logger.Warning(
                $"[{BoobsConstants.ModName}] Failed reading active party level from SaveServer ({ex.Message}); falling back to neutral level scaling.");
            return null;
        }
    }

    public static bool IsFikaHeadless(SptProfile? profile)
    {
        if (profile == null)
        {
            return false;
        }

        MemberCategory? memberCategory = profile.CharacterData?.PmcData?.Info?.MemberCategory;
        if (memberCategory.HasValue && (((int)memberCategory.Value & FikaHeadlessMemberCategoryBit) != 0))
        {
            return true;
        }

        string? username = profile.ProfileInfo?.Username;
        return !string.IsNullOrWhiteSpace(username)
               && username.Trim().StartsWith(FikaHeadlessUsernamePrefix, StringComparison.OrdinalIgnoreCase);
    }

    internal void RecordRouteObservation(
        string routeUrl,
        MongoId sessionId,
        Dictionary<string, object>? extensionData = null,
        DateTimeOffset? timestampUtc = null) =>
        _state.Record(routeUrl, sessionId, extensionData, timestampUtc);

    internal void SetClockForTest(Func<DateTimeOffset> utcNow) =>
        _state.SetClock(utcNow);

    internal void ResetForTest() =>
        _state.Reset();

    private static IReadOnlyList<RouteAction> BuildRoutes(
        TrackerState state,
        ISptLogger<SessionLevelTracker> logger) =>
    [
        CreateObserverRoute(LocalRaidStartRoute, state, logger),
        CreateObserverRoute(LocalRaidEndRoute, state, logger),
        CreateObserverRoute(FikaRaidCreateRoute, state, logger),
        CreateObserverRoute(FikaRaidJoinRoute, state, logger),
        CreateObserverRoute(FikaRaidLeaveRoute, state, logger),
        CreateObserverRoute(ClientGameStartRoute, state, logger)
    ];

    private static RouteAction<EmptyRequestData> CreateObserverRoute(
        string routeUrl,
        TrackerState state,
        ISptLogger<SessionLevelTracker> logger) =>
        new(
            routeUrl,
            (url, info, sessionId, output, _) =>
            {
                try
                {
                    state.Record(routeUrl, sessionId, info?.ExtensionData);
                }
                catch (Exception ex)
                {
                    logger.Warning($"[{BoobsConstants.ModName}] Failed observing route '{url}': {ex.Message}");
                }

                return ValueTask.FromResult(output ?? string.Empty);
            });

    private enum RaidMode
    {
        None = 0,
        Solo = 1,
        Fika = 2
    }

    private sealed class TrackerState
    {
        private readonly record struct FikaMemberEntry(string? ServerId, DateTimeOffset LastSeenUtc);

        private readonly Lock _sync = new();
        private readonly Dictionary<MongoId, FikaMemberEntry> _fikaMembers = [];
        private readonly Dictionary<string, MongoId> _fikaHostByServer = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<MongoId, DateTimeOffset> _recentGameStarts = [];

        private static readonly long MonotonicOrigin = Stopwatch.GetTimestamp();

        private Func<DateTimeOffset> _utcNow = static () => DateTimeOffset.UnixEpoch.Add(Stopwatch.GetElapsedTime(MonotonicOrigin));
        private RaidMode _mode = RaidMode.None;
        private (MongoId SessionId, DateTimeOffset StartedUtc)? _soloSession;
        private string? _activeFikaServerId;

        public void SetClock(Func<DateTimeOffset> utcNow) =>
            Volatile.Write(ref _utcNow, utcNow ?? throw new ArgumentNullException(nameof(utcNow)));

        public void Reset()
        {
            lock (_sync)
            {
                _fikaMembers.Clear();
                _fikaHostByServer.Clear();
                _recentGameStarts.Clear();
                _mode = RaidMode.None;
                _soloSession = null;
                _activeFikaServerId = null;
            }
        }

        public void Record(
            string routeUrl,
            MongoId sessionId,
            Dictionary<string, object>? extensionData = null,
            DateTimeOffset? timestampUtc = null)
        {
            DateTimeOffset now = timestampUtc ?? Volatile.Read(ref _utcNow)();

            lock (_sync)
            {
                PruneExpiredLocked(now);

                if (string.Equals(routeUrl, FikaRaidCreateRoute, StringComparison.OrdinalIgnoreCase))
                {
                    ExtractFikaIds(extensionData, out string? serverId, out MongoId? profileId);
                    MongoId hostSession = profileId ?? sessionId;
                    string resolvedServerId = !string.IsNullOrWhiteSpace(serverId)
                        ? serverId.Trim()
                        : hostSession.ToString();

                    EvictServersHostedByLocked(hostSession);
                    EvictFikaServerLocked(resolvedServerId);
                    _soloSession = null;
                    _mode = RaidMode.Fika;
                    _activeFikaServerId = resolvedServerId;
                    _fikaHostByServer[resolvedServerId] = hostSession;
                    _fikaMembers[hostSession] = new FikaMemberEntry(resolvedServerId, now);
                    _recentGameStarts[hostSession] = now;
                    return;
                }

                if (string.Equals(routeUrl, FikaRaidJoinRoute, StringComparison.OrdinalIgnoreCase))
                {
                    ExtractFikaIds(extensionData, out string? serverId, out MongoId? profileId);
                    MongoId memberSession = profileId ?? sessionId;
                    string? resolvedServerId = !string.IsNullOrWhiteSpace(serverId)
                        ? serverId.Trim()
                        : _activeFikaServerId;

                    EvictServersHostedByLocked(memberSession, exceptServerId: resolvedServerId);
                    _soloSession = null;
                    _mode = RaidMode.Fika;
                    if (!string.IsNullOrWhiteSpace(resolvedServerId))
                    {
                        _activeFikaServerId = resolvedServerId;
                    }

                    _fikaMembers[memberSession] = new FikaMemberEntry(resolvedServerId, now);
                    _recentGameStarts[memberSession] = now;
                    return;
                }

                if (string.Equals(routeUrl, FikaRaidLeaveRoute, StringComparison.OrdinalIgnoreCase))
                {
                    ExtractFikaIds(extensionData, out string? serverId, out MongoId? profileId);
                    MongoId leavingSession = profileId ?? sessionId;
                    _recentGameStarts[leavingSession] = now;
                    RemoveFikaMemberLocked(leavingSession, serverId);
                    return;
                }

                if (string.Equals(routeUrl, LocalRaidStartRoute, StringComparison.OrdinalIgnoreCase))
                {
                    _recentGameStarts[sessionId] = now;

                    // In FIKA co-op, the host (human or Headless) or a squadmate also invokes /client/match/local/start
                    // right after /fika/raid/create or /fika/raid/join; preserve the active FIKA squad even if another
                    // player's solo raid flipped _mode to RaidMode.Solo.
                    if (_fikaMembers.TryGetValue(sessionId, out FikaMemberEntry entry))
                    {
                        _fikaMembers[sessionId] = entry with { LastSeenUtc = now };
                        _soloSession = null;
                        _mode = RaidMode.Fika;
                        if (!string.IsNullOrWhiteSpace(entry.ServerId))
                        {
                            _activeFikaServerId = entry.ServerId;
                        }

                        return;
                    }

                    _mode = RaidMode.Solo;
                    _soloSession = (sessionId, now);
                    return;
                }

                if (string.Equals(routeUrl, LocalRaidEndRoute, StringComparison.OrdinalIgnoreCase))
                {
                    _recentGameStarts[sessionId] = now;
                    RemoveFikaMemberLocked(sessionId, explicitServerId: null);
                    if (_soloSession is { } solo && solo.SessionId == sessionId)
                    {
                        _soloSession = null;
                        if (_mode == RaidMode.Solo)
                        {
                            RestoreFikaOrClearModeLocked();
                        }
                    }

                    return;
                }

                if (string.Equals(routeUrl, ClientGameStartRoute, StringComparison.OrdinalIgnoreCase))
                {
                    _recentGameStarts[sessionId] = now;
                    if (IsFikaHostLocked(sessionId))
                    {
                        if (_fikaMembers.TryGetValue(sessionId, out FikaMemberEntry hostEntry))
                        {
                            _fikaMembers[sessionId] = hostEntry with { LastSeenUtc = now };
                        }
                    }
                    else
                    {
                        RemoveFikaMemberLocked(sessionId, explicitServerId: null);
                    }
                }
            }
        }

        public int? ComputePartyLevel(IReadOnlyDictionary<MongoId, SptProfile> profiles)
        {
            DateTimeOffset now = Volatile.Read(ref _utcNow)();

            List<MongoId> primaryCandidates = [];
            List<MongoId> fallbackGameStarts = [];
            RaidMode snapshotMode;

            lock (_sync)
            {
                PruneExpiredLocked(now);
                snapshotMode = _mode;

                if (snapshotMode == RaidMode.Fika)
                {
                    foreach (var (sessionId, entry) in _fikaMembers)
                    {
                        if (_activeFikaServerId == null
                            || entry.ServerId == null
                            || string.Equals(entry.ServerId, _activeFikaServerId, StringComparison.OrdinalIgnoreCase))
                        {
                            primaryCandidates.Add(sessionId);
                        }
                    }
                }
                else if (snapshotMode == RaidMode.Solo && _soloSession is { } solo)
                {
                    primaryCandidates.Add(solo.SessionId);
                }

                if (_recentGameStarts.Count > 0)
                {
                    foreach (MongoId id in _recentGameStarts.Keys)
                    {
                        fallbackGameStarts.Add(id);
                    }
                }
            }

            int? primaryLevel = AverageHumanLevels(primaryCandidates, profiles);
            if (primaryLevel.HasValue)
            {
                return primaryLevel;
            }

            // If FIKA Headless created a lobby before any human joined, or no raid trigger fired yet,
            // fall back to recently logged-in human sessions (never averaging inactive offline profiles).
            if (snapshotMode != RaidMode.Solo && fallbackGameStarts.Count > 0)
            {
                return AverageHumanLevels(fallbackGameStarts, profiles);
            }

            return null;
        }

        private static int? AverageHumanLevels(
            List<MongoId> sessionIds,
            IReadOnlyDictionary<MongoId, SptProfile> profiles)
        {
            if (sessionIds.Count == 0)
            {
                return null;
            }

            long sum = 0;
            int count = 0;
            foreach (MongoId sessionId in sessionIds)
            {
                if (TryReadEligibleHumanPmcLevel(profiles, sessionId, out int level))
                {
                    sum += level;
                    count++;
                }
            }

            if (count == 0)
            {
                return null;
            }

            return (int)Math.Round(sum / (double)count, MidpointRounding.AwayFromZero);
        }

        private static bool TryReadEligibleHumanPmcLevel(
            IReadOnlyDictionary<MongoId, SptProfile> profiles,
            MongoId sessionId,
            out int level)
        {
            level = 0;
            if (!profiles.TryGetValue(sessionId, out SptProfile? profile) || profile == null)
            {
                return false;
            }

            if (profile.ProfileInfo?.InvalidOrUnloadableProfile == true)
            {
                return false;
            }

            PmcInfo? pmcInfo = profile.CharacterData?.PmcData?.Info;
            if (pmcInfo == null)
            {
                return false;
            }

            if (IsFikaHeadless(profile))
            {
                return false;
            }

            level = Math.Max(BoobsConstants.MinPlayerLevel, pmcInfo.Level ?? BoobsConstants.MinPlayerLevel);
            return true;
        }

        private void RemoveFikaMemberLocked(MongoId sessionId, string? explicitServerId)
        {
            string? targetServerId = !string.IsNullOrWhiteSpace(explicitServerId) ? explicitServerId.Trim() : null;
            if (_fikaMembers.Remove(sessionId, out FikaMemberEntry removed) && targetServerId == null)
            {
                targetServerId = removed.ServerId;
            }

            if (targetServerId != null
                && _fikaHostByServer.TryGetValue(targetServerId, out MongoId hostId)
                && hostId == sessionId)
            {
                EvictFikaServerLocked(targetServerId);
            }

            ReconcileActiveFikaServerLocked();
        }

        private void EvictServersHostedByLocked(MongoId hostSession, string? exceptServerId = null)
        {
            if (_fikaHostByServer.Count == 0)
            {
                return;
            }

            List<string>? serversToEvict = null;
            foreach (var (serverId, hostId) in _fikaHostByServer)
            {
                if (hostId == hostSession
                    && (exceptServerId == null
                        || !string.Equals(serverId, exceptServerId, StringComparison.OrdinalIgnoreCase)))
                {
                    serversToEvict ??= [];
                    serversToEvict.Add(serverId);
                }
            }

            if (serversToEvict == null)
            {
                return;
            }

            foreach (string serverId in serversToEvict)
            {
                EvictFikaServerLocked(serverId);
            }

            ReconcileActiveFikaServerLocked();
        }

        private void EvictFikaServerLocked(string serverId)
        {
            _fikaHostByServer.Remove(serverId);

            List<MongoId>? membersToRemove = null;
            foreach (var (memberId, entry) in _fikaMembers)
            {
                if (string.Equals(entry.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
                {
                    membersToRemove ??= [];
                    membersToRemove.Add(memberId);
                }
            }

            if (membersToRemove != null)
            {
                foreach (MongoId memberId in membersToRemove)
                {
                    _fikaMembers.Remove(memberId);
                }
            }

            if (string.Equals(_activeFikaServerId, serverId, StringComparison.OrdinalIgnoreCase))
            {
                _activeFikaServerId = null;
            }
        }

        private bool IsFikaHostLocked(MongoId sessionId)
        {
            foreach (MongoId hostId in _fikaHostByServer.Values)
            {
                if (hostId == sessionId)
                {
                    return true;
                }
            }

            return false;
        }

        private void RestoreFikaOrClearModeLocked()
        {
            if (_fikaMembers.Count > 0)
            {
                _mode = RaidMode.Fika;
                ReconcileActiveFikaServerLocked();
            }
            else
            {
                _mode = RaidMode.None;
                _activeFikaServerId = null;
            }
        }

        private void ReconcileActiveFikaServerLocked()
        {
            if (_fikaMembers.Count == 0)
            {
                _activeFikaServerId = null;
                if (_mode == RaidMode.Fika)
                {
                    _mode = RaidMode.None;
                }

                return;
            }

            if (_activeFikaServerId != null)
            {
                foreach (FikaMemberEntry entry in _fikaMembers.Values)
                {
                    if (string.Equals(entry.ServerId, _activeFikaServerId, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }

            string? bestServerId = null;
            DateTimeOffset bestSeen = DateTimeOffset.MinValue;
            foreach (FikaMemberEntry entry in _fikaMembers.Values)
            {
                if (string.IsNullOrWhiteSpace(entry.ServerId))
                {
                    continue;
                }

                if (bestServerId == null
                    || entry.LastSeenUtc > bestSeen
                    || (entry.LastSeenUtc == bestSeen
                        && string.Compare(entry.ServerId, bestServerId, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    bestServerId = entry.ServerId;
                    bestSeen = entry.LastSeenUtc;
                }
            }

            _activeFikaServerId = bestServerId;
        }

        private static bool IsExpired(DateTimeOffset now, DateTimeOffset recordedUtc, TimeSpan ttl) =>
            (now - recordedUtc) > ttl;

        private void PruneExpiredLocked(DateTimeOffset now)
        {
            if (_soloSession is { } solo && IsExpired(now, solo.StartedUtc, SoloSessionTtl))
            {
                _soloSession = null;
                if (_mode == RaidMode.Solo)
                {
                    RestoreFikaOrClearModeLocked();
                }
            }

            if (_fikaMembers.Count > 0)
            {
                List<MongoId>? expiredMembers = null;
                foreach (var (memberId, entry) in _fikaMembers)
                {
                    if (IsExpired(now, entry.LastSeenUtc, FikaSessionTtl))
                    {
                        expiredMembers ??= [];
                        expiredMembers.Add(memberId);
                    }
                }

                if (expiredMembers != null)
                {
                    foreach (MongoId memberId in expiredMembers)
                    {
                        RemoveFikaMemberLocked(memberId, explicitServerId: null);
                    }
                }
            }

            if (_fikaHostByServer.Count > 0)
            {
                List<string>? orphanedServers = null;
                foreach (var (serverId, hostId) in _fikaHostByServer)
                {
                    if (!_fikaMembers.TryGetValue(hostId, out FikaMemberEntry hostEntry)
                        || !string.Equals(hostEntry.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
                    {
                        orphanedServers ??= [];
                        orphanedServers.Add(serverId);
                    }
                }

                if (orphanedServers != null)
                {
                    foreach (string serverId in orphanedServers)
                    {
                        EvictFikaServerLocked(serverId);
                    }

                    ReconcileActiveFikaServerLocked();
                }
            }

            if (_recentGameStarts.Count > 0)
            {
                List<MongoId>? expiredStarts = null;
                foreach (var (sessionId, startedUtc) in _recentGameStarts)
                {
                    if (IsExpired(now, startedUtc, RecentGameStartWindow))
                    {
                        expiredStarts ??= [];
                        expiredStarts.Add(sessionId);
                    }
                }

                if (expiredStarts != null)
                {
                    foreach (MongoId sessionId in expiredStarts)
                    {
                        _recentGameStarts.Remove(sessionId);
                    }
                }
            }
        }

        private static void ExtractFikaIds(
            Dictionary<string, object>? extensionData,
            out string? serverId,
            out MongoId? profileId)
        {
            serverId = TryReadNonEmptyStringProperty(extensionData, "serverId")
                ?? TryReadNonEmptyStringProperty(extensionData, "raidId");

            string? rawProfileId = TryReadNonEmptyStringProperty(extensionData, "profileId");
            if (ConfigLoader.TryParseMongoId(rawProfileId, out MongoId parsed))
            {
                profileId = parsed;
                return;
            }

            string? rawPlayerId = TryReadNonEmptyStringProperty(extensionData, "playerId");
            profileId = ConfigLoader.TryParseMongoId(rawPlayerId, out MongoId fallbackParsed)
                ? fallbackParsed
                : (MongoId?)null;
        }

        private static string? TryReadNonEmptyStringProperty(Dictionary<string, object>? extensionData, string propertyName)
        {
            string? value = TryReadStringProperty(extensionData, propertyName);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string? TryReadStringProperty(Dictionary<string, object>? extensionData, string propertyName)
        {
            if (extensionData == null || extensionData.Count == 0)
            {
                return null;
            }

            foreach (var (key, rawValue) in extensionData)
            {
                if (!string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (rawValue is string str)
                {
                    return str;
                }

                if (rawValue is JsonElement element && element.ValueKind == JsonValueKind.String)
                {
                    return element.GetString();
                }
            }

            return null;
        }
    }
}
