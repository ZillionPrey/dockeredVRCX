using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace VRCXWeb
{
    /// <summary>
    /// Server-side friend activity logger.
    ///
    /// The Vue frontend only records friends' Online/Offline feed entries while a
    /// browser tab is open: its update loop and the VRChat pipeline WebSocket live
    /// in the page, so with no device on the site nothing polls VRChat and events
    /// are missed. This service mirrors that logging inside the web host so the
    /// entries keep being written to the shared SQLite database around the clock.
    ///
    /// How it works:
    ///   - every VRCX_SERVER_LOG_INTERVAL seconds (default 60) it fetches the
    ///     online/active friends list (auth/user/friends?offline=false) through
    ///     the cookie-authenticated WebApi and diffs it against the last seen
    ///     presence state;
    ///   - once an hour it also walks the offline page (offline=true) so friends
    ///     added or removed in the meantime stay in sync;
    ///   - transitions follow the frontend rules (src/coordinators/friendPresenceCoordinator.js):
    ///     an Online entry is written when a friend moves into the in-game state,
    ///     an Offline entry when they leave it (active/web counts as leaving);
    ///     leaving is delayed by the same 170s pending-offline window that
    ///     absorbs presence flapping, and only a return to in-game cancels it;
    ///   - inserts reuse the frontend's dedupe rule (skip when the same
    ///     user/type/location was logged recently, widened here because server
    ///     detection lags an event by up to one poll), so an open tab and this
    ///     service never double-log the same event.
    ///
    /// Configuration (environment variables):
    ///   VRCX_SERVER_LOGGING       false/0/off/no disables the logger (default: enabled)
    ///   VRCX_SERVER_LOG_INTERVAL  polling period in seconds (default 60, minimum 15)
    /// </summary>
    public sealed class FriendActivityLogger : IDisposable
    {
        private const string ApiBase = "https://api.vrchat.cloud/api/1";

        // mirrors the frontend bulk fetch (src/stores/friend.js)
        private const int PageSize = 50;
        private const int MaxOffset = 7500;
        private const int PageDelayMs = 150;

        // mirrors pendingOfflineDelay in src/stores/friend.js: wait this long
        // after a friend leaves the in-game state before logging them Offline
        private const long PendingOfflineDelayMs = 170_000;

        // The frontend dedupes identical entries within 60s (src/services/database/feed.js).
        // Server detection can lag an event by up to one poll interval on top of that,
        // so use a wider window for the server's own inserts; a genuine repeat inside
        // it would need a full state cycle at the same location, which the frontend
        // would already have written.
        private const long DedupeWindowMs = 300_000;

        private const int FullScanIntervalSeconds = 3600;
        private const int DefaultIntervalSeconds = 60;
        private const int MinIntervalSeconds = 15;

        private const int NameCacheTtlSeconds = 600;
        private const int NameFailureCacheTtlSeconds = 60;
        private const int NameCacheMaxEntries = 2000;

        private static readonly Regex ValidTableNameRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        private readonly VRCX.WebApi _webApi;
        private readonly VRCX.SQLite _sqlite;
        private readonly int _intervalSeconds;

        private CancellationTokenSource? _cts;
        private Task? _loopTask;
        private bool _enabled = true;

        // logged-in session state; the feed table name is derived from the user id
        private string _userId = "";
        private string _tablePrefix = "";
        private bool _sessionActive;
        private bool _seeded;
        private DateTime _lastFullScanUtc = DateTime.MinValue;
        private DateTime _backoffUntilUtc = DateTime.MinValue;

        private readonly Dictionary<string, FriendState> _friends = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NameCacheEntry> _worldNameCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NameCacheEntry> _groupNameCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _throttledLogTimes = new(StringComparer.Ordinal);

        private string OnlineOfflineTable => $"{_tablePrefix}_feed_online_offline";

        private FriendActivityLogger(VRCX.WebApi webApi, VRCX.SQLite sqlite)
        {
            _webApi = webApi;
            _sqlite = sqlite;
            _intervalSeconds = ReadIntervalSeconds();
        }

        /// <summary>
        /// Creates and starts the logger unless VRCX_SERVER_LOGGING disables it.
        /// </summary>
        public static FriendActivityLogger? Create(VRCX.WebApi webApi, VRCX.SQLite sqlite)
        {
            if (!ReadEnabled())
            {
                Log("Server-side friend activity logging is disabled (VRCX_SERVER_LOGGING).");
                return null;
            }

            var logger = new FriendActivityLogger(webApi, sqlite);
            logger.Start();
            return logger;
        }

        public void Start()
        {
            if (_loopTask != null)
                return;

            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
            Log(
                $"Server-side friend activity logging started " +
                $"(poll every {_intervalSeconds}s, full scan every {FullScanIntervalSeconds / 60}min)"
            );
        }

        public void Dispose()
        {
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already disposed
            }

            try
            {
                _loopTask?.Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException)
            {
                // the loop swallows its own exceptions; nothing to do here
            }

            _cts?.Dispose();
        }

        /// <summary>
        /// Presence states, mirroring the frontend's friend state model. Only
        /// transitions across the InGame boundary produce feed entries.
        /// </summary>
        private enum FriendPresence
        {
            Offline,
            /// <summary>On the website (platform 'web'); counts as not in-game.</summary>
            Active,
            /// <summary>In VRChat (any non-web platform).</summary>
            InGame
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogThrottled($"Friend activity logger tick failed: {ex.Message}");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_intervalSeconds), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            if (!_enabled)
                return;

            if (DateTime.UtcNow < _backoffUntilUtc)
                return;

            if (_userId.Length == 0)
            {
                await EnsureSessionAsync(ct);
                if (_userId.Length == 0)
                    return;
            }

            var fullScan =
                !_seeded || (DateTime.UtcNow - _lastFullScanUtc).TotalSeconds >= FullScanIntervalSeconds;

            var onlineResult = await FetchFriendsAsync(offline: false, ct);
            if (onlineResult.Result != FetchResult.Ok)
            {
                HandleFetchFailure(onlineResult.Result);
                return;
            }

            var snapshot = onlineResult.Friends!;
            if (fullScan)
            {
                var offlineResult = await FetchFriendsAsync(offline: true, ct);
                if (offlineResult.Result != FetchResult.Ok)
                {
                    HandleFetchFailure(offlineResult.Result);
                    return;
                }

                snapshot.AddRange(offlineResult.Friends!);
            }

            var inGameCount = 0;
            foreach (var friend in snapshot)
            {
                if (friend.Presence != FriendPresence.Offline)
                    inGameCount++;
            }

            await ApplySnapshotAsync(snapshot, fullScan, ct);

            if (fullScan)
            {
                _seeded = true;
                _lastFullScanUtc = DateTime.UtcNow;
                Log($"Full friend scan done: tracking {_friends.Count} friends ({inGameCount} online/active)");
            }

            await ProcessPendingOfflineAsync(ct);
        }

        /// <summary>
        /// Confirms the VRChat session is still valid and (re)learns which user
        /// is logged in, so the per-user feed tables can be addressed.
        /// </summary>
        private async Task EnsureSessionAsync(CancellationToken ct)
        {
            var (status, body) = await ApiGetAsync("auth/user", ct);
            if (status == 200)
            {
                string? id = null;
                try
                {
                    id = JObject.Parse(body)["id"]?.Value<string>();
                }
                catch (Exception)
                {
                    // fall through to the logged-out handling below
                }

                if (string.IsNullOrEmpty(id))
                {
                    LogThrottled("auth/user returned no id; treating the session as logged out");
                    SetSessionActive(false);
                    return;
                }

                if (id != _userId)
                {
                    _userId = id;
                    _tablePrefix = BuildTablePrefix(id);
                    _seeded = false;
                    _friends.Clear();
                    if (!EnsureTable())
                        return;
                }

                SetSessionActive(true);
            }
            else if (status == 401)
            {
                SetSessionActive(false);
            }
            else
            {
                LogThrottled($"auth/user request failed ({status}); will retry next tick");
            }
        }

        private void SetSessionActive(bool active)
        {
            if (_sessionActive == active)
                return;

            _sessionActive = active;
            Log(
                active
                    ? $"VRChat session found - server-side friend activity logging active for user {_userId}"
                    : "No VRChat session - server-side friend activity logging idle"
            );
        }

        /// <summary>
        /// Creates the feed table when the frontend never initialized it for this
        /// user yet. Mirrors the schema in src/services/database/index.js.
        /// </summary>
        private bool EnsureTable()
        {
            if (!ValidTableNameRegex.IsMatch(_tablePrefix))
            {
                Log($"Refusing to write to table prefix '{_tablePrefix}'");
                _userId = "";
                return false;
            }

            var table = OnlineOfflineTable;
            try
            {
                _sqlite.ExecuteNonQuery(
                    $"CREATE TABLE IF NOT EXISTS {table} " +
                    "(id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, " +
                    "type TEXT, location TEXT, world_name TEXT, time INTEGER, group_name TEXT)",
                    null
                );
                _sqlite.ExecuteNonQuery(
                    $"CREATE INDEX IF NOT EXISTS {table}_user_created_idx ON {table} (user_id, created_at)",
                    null
                );
            }
            catch (Exception ex)
            {
                Log($"Could not prepare {table}: {ex.Message}; disabling server-side friend activity logging");
                _enabled = false;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Diffs one friends snapshot against the tracked presence state and
        /// logs Online/Offline transitions.
        /// </summary>
        /// <param name="snapshot">Online-only list (partial) or online+offline (full).</param>
        /// <param name="full">True when the snapshot covers the whole friend list.</param>
        private async Task ApplySnapshotAsync(List<FriendInfo> snapshot, bool full, CancellationToken ct)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var seen = new HashSet<string>(snapshot.Count, StringComparer.Ordinal);

            foreach (var friend in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                seen.Add(friend.Id);

                if (_friends.TryGetValue(friend.Id, out var state))
                {
                    if (friend.Presence == FriendPresence.InGame)
                    {
                        // only a return to the in-game state cancels a pending
                        // Offline entry (mirrors runUpdateFriendFlow)
                        if (state.PendingOffline)
                            state.PendingOffline = false;

                        if (state.Presence != FriendPresence.InGame)
                        {
                            state.Presence = FriendPresence.InGame;
                            state.Location = friend.Location;
                            state.LocationChangedAtMs = nowMs;
                            state.DisplayName = friend.DisplayName;
                            await WritePresenceEntryAsync("Online", state, nowMs);
                        }
                        else
                        {
                            state.DisplayName = friend.DisplayName;
                            if (state.Location != friend.Location)
                            {
                                // moved: no feed entry, the frontend only tracks
                                // Online/Offline transitions here
                                state.Location = friend.Location;
                                state.LocationChangedAtMs = nowMs;
                            }
                        }
                    }
                    else
                    {
                        state.DisplayName = friend.DisplayName;
                        if (state.Presence == FriendPresence.InGame)
                        {
                            // left the game (to the website or fully offline):
                            // schedule the delayed Offline entry. The tracked
                            // presence stays InGame meanwhile, mirroring the
                            // frontend keeping ctx.state === 'online' until the
                            // delayed entry is written.
                            BeginPendingOffline(state, nowMs, friend.Presence);
                        }

                        // friends who are not in-game keep their last known
                        // location so the delayed Offline entry can name the
                        // world they left; active<->offline flips write nothing
                    }
                }
                else
                {
                    // first time seeing this friend: seed silently, exactly like
                    // the frontend's addFriend, which writes no feed entries
                    _friends[friend.Id] = new FriendState(friend.Id)
                    {
                        DisplayName = friend.DisplayName,
                        Presence = friend.Presence,
                        Location = friend.Presence == FriendPresence.InGame ? friend.Location : "",
                        LocationChangedAtMs = nowMs
                    };
                }
            }

            if (full)
            {
                // A friend missing from a complete snapshot was removed from the
                // friend list (or, rarely, slipped between the two paged
                // fetches); the frontend simply drops them (deleteFriend in
                // src/stores/friend.js refreshFriendsStatus) and writes no feed
                // entry, so we do the same. A slip-between-fetches friend is
                // re-seeded silently by the next scan, exactly like the
                // frontend's addFriend.
                foreach (var pair in _friends.ToList())
                {
                    if (!seen.Contains(pair.Key))
                        _friends.Remove(pair.Key);
                }
            }
            else
            {
                // online-only snapshot: everybody still in-game must appear in
                // it. Absence is our only offline signal (no pipeline feed
                // here), so route the friend through the pending-offline
                // delay: if they reappear in-game before it elapses the entry
                // is cancelled, which absorbs snapshot glitches and presence
                // flapping.
                foreach (var pair in _friends)
                {
                    if (
                        pair.Value.Presence == FriendPresence.InGame
                        && !pair.Value.PendingOffline
                        && !seen.Contains(pair.Key)
                    )
                    {
                        BeginPendingOffline(pair.Value, nowMs, FriendPresence.Offline);
                    }
                }
            }
        }

        private static void BeginPendingOffline(FriendState state, long nowMs, FriendPresence newState)
        {
            if (state.PendingOffline)
                return;

            state.PendingOffline = true;
            state.PendingOfflineStartMs = nowMs;
            state.PendingOfflineNewState = newState;
        }

        /// <summary>
        /// Writes the Offline entries whose pending-offline delay has elapsed.
        /// Mirrors runPendingOfflineTickFlow + runUpdateFriendDelayedCheckFlow.
        /// </summary>
        private async Task ProcessPendingOfflineAsync(CancellationToken ct)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var pair in _friends.ToList())
            {
                ct.ThrowIfCancellationRequested();
                var state = pair.Value;
                if (!state.PendingOffline)
                    continue;

                if (nowMs - state.PendingOfflineStartMs < PendingOfflineDelayMs)
                    continue;

                state.PendingOffline = false;
                await WritePresenceEntryAsync("Offline", state, nowMs);

                // the frontend commits the new state once the delayed entry is
                // written (ctx.state = newState), so a later return to the game
                // produces an Online entry
                state.Presence = state.PendingOfflineNewState;
            }
        }

        /// <summary>
        /// Inserts one feed_online_offline row using the frontend's dedupe SQL
        /// (src/services/database/feed.js addOnlineOfflineToDatabase).
        /// </summary>
        private async Task WritePresenceEntryAsync(string type, FriendState state, long nowMs)
        {
            if (_tablePrefix.Length == 0 || !ValidTableNameRegex.IsMatch(_tablePrefix))
                return;

            var (worldName, groupName) = await ResolveLocationNamesAsync(state.Location);
            var table = OnlineOfflineTable;

            // the frontend logs time as '' for Online entries and as the
            // milliseconds spent in the location for Offline entries
            var time = type == "Offline"
                ? (nowMs - state.LocationChangedAtMs).ToString(CultureInfo.InvariantCulture)
                : "";

            var sql =
                $"INSERT INTO {table} (created_at, user_id, display_name, type, location, world_name, time, group_name)\n" +
                "SELECT @created_at, @user_id, @display_name, @type, @location, @world_name, @time, @group_name\n" +
                "WHERE NOT EXISTS (\n" +
                $"    SELECT 1 FROM {table}\n" +
                "    WHERE user_id = @user_id AND type = @type AND location IS @location AND created_at > @cutoff\n" +
                ")";

            var args = new Dictionary<string, object>
            {
                ["@created_at"] = ToIso(nowMs),
                ["@user_id"] = state.UserId,
                ["@display_name"] = state.DisplayName,
                ["@type"] = type,
                ["@location"] = state.Location,
                ["@world_name"] = worldName,
                ["@time"] = time,
                ["@group_name"] = groupName,
                ["@cutoff"] = ToIso(nowMs - DedupeWindowMs)
            };

            try
            {
                var rowId = _sqlite.ExecuteInsert(sql, args);
                if (rowId > 0)
                    Log($"Logged {type}: {state.DisplayName} ({state.UserId})");
                else
                    Log($"Skipped duplicate {type} for {state.DisplayName} ({state.UserId})");
            }
            catch (Exception ex)
            {
                LogThrottled($"Failed to write {type} entry for {state.DisplayName}: {ex.Message}");
            }
        }

        private enum FetchResult
        {
            Ok,
            Unauthorized,
            RateLimited,
            Error
        }

        private readonly record struct FetchOutcome(FetchResult Result, List<FriendInfo>? Friends);

        private sealed class FriendInfo
        {
            public string Id = "";
            public string DisplayName = "";
            public string Location = "";
            public FriendPresence Presence;
        }

        private sealed class FriendState(string userId)
        {
            public string UserId { get; } = userId;
            public string DisplayName = "";
            public string Location = "";
            public FriendPresence Presence;
            public long LocationChangedAtMs;
            public bool PendingOffline;
            public long PendingOfflineStartMs;

            /// <summary>Where the friend was seen when the pending Offline started.</summary>
            public FriendPresence PendingOfflineNewState;
        }

        private readonly record struct NameCacheEntry(string Name, DateTime ExpiresUtc);

        /// <summary>
        /// Fetches the friends list page by page. offline=false returns the
        /// online/active friends, offline=true the offline ones - same query
        /// shape the frontend bulk refresh uses.
        /// </summary>
        private async Task<FetchOutcome> FetchFriendsAsync(bool offline, CancellationToken ct)
        {
            var all = new List<FriendInfo>();
            var offset = 0;

            while (offset <= MaxOffset)
            {
                ct.ThrowIfCancellationRequested();

                var query = $"auth/user/friends?n={PageSize}&offset={offset}&offline={(offline ? "true" : "false")}";
                var (status, body) = await ApiGetAsync(query, ct);

                if (status == 401)
                    return new FetchOutcome(FetchResult.Unauthorized, null);

                if (status == 429)
                    return new FetchOutcome(FetchResult.RateLimited, null);

                if (status != 200)
                {
                    LogThrottled($"auth/user/friends (offline={offline}) returned status {status}");
                    return new FetchOutcome(FetchResult.Error, null);
                }

                JArray? array = null;
                try
                {
                    array = JArray.Parse(body);
                }
                catch (Exception)
                {
                    // fall through to the unparsable handling below
                }

                if (array == null)
                {
                    LogThrottled("auth/user/friends returned unparsable JSON");
                    return new FetchOutcome(FetchResult.Error, null);
                }

                foreach (var item in array)
                {
                    if (item is not JObject user)
                        continue;

                    var id = user["id"]?.Value<string>();
                    var displayName = user["displayName"]?.Value<string>();
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(displayName))
                        continue;

                    // mirrors the frontend state mapping (src/stores/friend.js
                    // refetchBrokenFriends): platform 'web' is active, any other
                    // platform is in-game, no platform is offline
                    var platform = user["platform"]?.Value<string>() ?? "";
                    var presence = platform.Length == 0
                        ? FriendPresence.Offline
                        : platform == "web"
                            ? FriendPresence.Active
                            : FriendPresence.InGame;

                    all.Add(new FriendInfo
                    {
                        Id = id,
                        DisplayName = displayName,
                        Location = user["location"]?.Value<string>() ?? "",
                        Presence = presence
                    });
                }

                if (array.Count < PageSize)
                    break;

                offset += PageSize;
                await Task.Delay(PageDelayMs, ct);
            }

            return new FetchOutcome(FetchResult.Ok, all);
        }

        private void HandleFetchFailure(FetchResult result)
        {
            switch (result)
            {
                case FetchResult.Unauthorized:
                    // session expired or was cleared: drop the cached identity so
                    // the next successful login re-seeds from scratch
                    _userId = "";
                    _tablePrefix = "";
                    _seeded = false;
                    _friends.Clear();
                    SetSessionActive(false);
                    break;

                case FetchResult.RateLimited:
                    var backoff = Math.Max(_intervalSeconds * 2, 120);
                    _backoffUntilUtc = DateTime.UtcNow.AddSeconds(backoff);
                    Log($"VRChat API rate limit hit; pausing friend polling for {backoff}s");
                    break;

                case FetchResult.Error:
                    LogThrottled("Friend polling request failed; retrying next tick");
                    break;
            }
        }

        /// <summary>
        /// Resolves the world/group names for an instance location, mirroring
        /// getWorldName/getGroupName in src/shared/utils.
        /// </summary>
        private async Task<(string WorldName, string GroupName)> ResolveLocationNamesAsync(string location)
        {
            if (!TryParseLocation(location, out var worldId, out var groupId))
                return ("", "");

            var worldName =
                worldId.Length > 0 ? await GetCachedNameAsync(_worldNameCache, $"worlds/{worldId}", "world") : "";
            var groupName =
                groupId.Length > 0
                    ? await GetCachedNameAsync(_groupNameCache, $"groups/{groupId}?includeRoles=false", "group")
                    : "";
            return (worldName, groupName);
        }

        /// <summary>
        /// Minimal port of parseLocation (src/shared/utils/locationParser.js):
        /// extracts the world id and the group id from an instance location.
        /// </summary>
        private static bool TryParseLocation(string? location, out string worldId, out string groupId)
        {
            worldId = "";
            groupId = "";

            var tag = location ?? "";
            if (tag.Length == 0 || tag.StartsWith("local", StringComparison.Ordinal))
                return false;

            if (
                tag is "offline"
                or "offline:offline"
                or "private"
                or "private:private"
                or "traveling"
                or "traveling:traveling"
            )
                return false;

            // parseLocation only fills worldId/instanceId when a ':' is present
            var sep = tag.IndexOf(':');
            if (sep < 0)
                return false;

            worldId = tag[..sep];
            var instanceId = tag[(sep + 1)..];

            // qualifiers ride along after '~' (e.g. 12345~group(grp_x)~region(uswest));
            // the first part is the instance name and carries no qualifier
            var parts = instanceId.Split('~');
            for (var i = 1; i < parts.Length; i++)
            {
                var part = parts[i];
                if (
                    part.Length > 7
                    && part.StartsWith("group(", StringComparison.Ordinal)
                    && part.EndsWith(")", StringComparison.Ordinal)
                )
                {
                    groupId = part.Substring(6, part.Length - 7);
                }
            }

            return worldId.Length > 0;
        }

        private async Task<string> GetCachedNameAsync(
            Dictionary<string, NameCacheEntry> cache,
            string path,
            string what
        )
        {
            if (cache.TryGetValue(path, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
                return cached.Name;

            var (status, body) = await ApiGetAsync(path, CancellationToken.None);
            var name = "";
            if (status == 200)
            {
                try
                {
                    name = JObject.Parse(body)["name"]?.Value<string>() ?? "";
                }
                catch (Exception)
                {
                    name = "";
                }
            }
            else
            {
                LogThrottled($"{what} lookup {path} returned status {status}");
            }

            if (cache.Count >= NameCacheMaxEntries)
                cache.Clear();

            var ttl = name.Length > 0 ? NameCacheTtlSeconds : NameFailureCacheTtlSeconds;
            cache[path] = new NameCacheEntry(name, DateTime.UtcNow.AddSeconds(ttl));
            return name;
        }

        private async Task<(int Status, string Body)> ApiGetAsync(string path, CancellationToken ct)
        {
            try
            {
                var result = await _webApi.Execute(new Dictionary<string, object>
                {
                    ["url"] = $"{ApiBase}/{path}",
                    ["method"] = "GET"
                });
                return (result.Item1, result.Item2 ?? "");
            }
            catch (Exception ex)
            {
                LogThrottled($"Web request to {path} threw: {ex.Message}");
                return (-1, "");
            }
        }

        /// <summary>
        /// Mirrors dbVars.userPrefix in src/services/database/index.js: strip
        /// dashes/underscores from the user id, keep it a valid table prefix.
        /// </summary>
        private static string BuildTablePrefix(string userId)
        {
            var prefix = userId.Replace("-", "").Replace("_", "");
            if (prefix.Length > 0 && prefix[0] is >= '0' and <= '9')
                prefix = "_" + prefix;
            return prefix;
        }

        /// <summary>
        /// Formats a timestamp exactly the way existing rows look: the frontend
        /// sends ISO strings through the interop bridge, where Newtonsoft turns
        /// them into UTC DateTimes and System.Data.SQLite stores them as
        /// "yyyy-MM-dd HH:mm:ss.FFFFFFF" + "Z" (space separator, F-format
        /// fraction with trailing zeros stripped). The dedupe SQL compares
        /// created_at strings, so rows written here must be byte-identical in
        /// shape to the frontend's, or the comparison silently fails.
        /// </summary>
        private static string ToIso(long unixTimeMs)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(unixTimeMs).UtcDateTime;
            return dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "Z";
        }

        private void LogThrottled(string message, int intervalSeconds = 600)
        {
            var now = DateTime.UtcNow;
            if (_throttledLogTimes.TryGetValue(message, out var last) && (now - last).TotalSeconds < intervalSeconds)
                return;

            _throttledLogTimes[message] = now;
            Log(message);
        }

        private static bool ReadEnabled()
        {
            var value = Environment.GetEnvironmentVariable("VRCX_SERVER_LOGGING");
            if (string.IsNullOrWhiteSpace(value))
                return true;

            value = value.Trim();
            return !(
                value == "0"
                || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                || value.Equals("off", StringComparison.OrdinalIgnoreCase)
                || value.Equals("no", StringComparison.OrdinalIgnoreCase)
            );
        }

        private static int ReadIntervalSeconds()
        {
            var value = Environment.GetEnvironmentVariable("VRCX_SERVER_LOG_INTERVAL");
            if (int.TryParse(value, out var seconds) && seconds >= MinIntervalSeconds)
                return seconds;

            if (!string.IsNullOrWhiteSpace(value))
                Log($"Invalid VRCX_SERVER_LOG_INTERVAL '{value}'; using {DefaultIntervalSeconds}s");

            return DefaultIntervalSeconds;
        }

        private static void Log(string message)
        {
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} [friend-activity] {message}");
        }
    }
}