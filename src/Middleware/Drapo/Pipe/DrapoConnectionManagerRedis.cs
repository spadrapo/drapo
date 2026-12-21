using Newtonsoft.Json;
using StackExchange.Redis;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace Sysphera.Middleware.Drapo.Pipe
{
    /// <summary>
    /// Keeps the pipe connections in Redis so that every container behind a backplane sees them.
    /// Layout:
    ///   drapo_connections:&lt;domain&gt;  hash, field = connection id, value = serialized DrapoConnection
    ///   drapo_connections_domains      set of the domains that have (or had) connections
    /// A lookup, a count or a broadcast reads one hash, so nothing on the connection path scans the keyspace,
    /// and a domain never sees the connections of another domain that starts with the same text.
    /// Check() visits the hashes of the known domains instead of scanning the keyspace.
    /// </summary>
    public class DrapoConnectionManagerRedis : IDrapoConnectionManager
    {
        private const string ConnectionsKeyPrefix = "drapo_connections:";
        private const string DomainsKey = "drapo_connections_domains";
        // Layout before #731: one string key per connection, found with SCAN. Containers still on an older version keep
        // writing it during a rolling deploy, so for one release a connection missing from the hash is still looked up there
        // by key (never scanned); remove it in a later release.
        private const string LegacyConnectionKeyPrefix = "drapo_connection_";
        // Updates a field only while it exists. One key, so it works on a cluster, and atomic without WATCH,
        // so changes to other connections of the domain never make an identify fail.
        private const string HashSetIfExistsScript = "if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then redis.call('HSET', KEYS[1], ARGV[1], ARGV[2]) return 1 end return 0";
        // Replace or delete a legacy key only while it still holds the record that was read and validated, so a record that an
        // older container wrote in between (possibly of another domain: the legacy key is ambiguous) is never touched.
        private const string LegacySetIfUnchangedScript = "if redis.call('GET', KEYS[1]) == ARGV[1] then redis.call('SET', KEYS[1], ARGV[2]) return 1 end return 0";
        private const string LegacyDeleteIfUnchangedScript = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end return 0";

        private readonly ConnectionMultiplexer _connection = null;
        // The connections this process created and has not removed. They are alive by definition, even before the SignalR
        // backplane subscription Check looks for is visible (the startup Check runs in the background).
        private readonly ConcurrentDictionary<string, bool> _created = new ConcurrentDictionary<string, bool>();

        /// <summary>
        /// The startup cleanup (legacy keys of gone containers, then Check). It runs in the background so that resolving the
        /// manager never waits for it, and a failure is traced instead of failing the manager: it is only cleanup.
        /// </summary>
        public Task Initialization { get; }

        public DrapoConnectionManagerRedis(DrapoMiddlewareOptions options)
        {
            _connection = ConnectionMultiplexer.Connect(options.BackplaneRedis);
            this.Initialization = Task.Run(this.InitializeAsync);
        }

        private async Task InitializeAsync()
        {
            try
            {
                await this.RemoveLegacyConnectionsAsync();
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"Drapo: the startup cleanup of the legacy Redis pipe connections failed: {exception}");
            }
            try
            {
                await this.CheckAsync();
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"Drapo: the startup check of the Redis pipe connections failed: {exception}");
            }
        }

        private static RedisKey CreateDomainKey(string domain)
        {
            return ($"{ConnectionsKeyPrefix}{domain ?? string.Empty}");
        }

        private static RedisKey CreateLegacyConnectionKey(string domain, string connectionId)
        {
            return ($"{LegacyConnectionKeyPrefix}{domain}_{connectionId}");
        }

        private static string CreateOwnedKey(string domain, string connectionId)
        {
            return ($"{domain ?? string.Empty}\n{connectionId}");
        }

        #region Sync
        // The sync members use the sync Redis API, which is completed by the multiplexer itself and needs no thread-pool
        // thread, so they never block one thread while waiting for another.
        public void Create(string domain, string connectionId, string containerId)
        {
            IDatabase database = _connection.GetDatabase();
            DrapoConnection connection = new DrapoConnection(connectionId, domain, containerId);
            string owned = CreateOwnedKey(domain, connectionId);
            string data = Serialize(connection);
            _created[owned] = true;
            try
            {
                database.SetAdd(DomainsKey, domain ?? string.Empty);
                database.HashSet(CreateDomainKey(domain), connectionId, data);
            }
            catch
            {
                _created.TryRemove(owned, out _);
                throw;
            }
        }

        public bool Remove(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            try
            {
                if (database.HashDelete(CreateDomainKey(domain), connectionId))
                    return (true);
                // A connection of a container on an older version.
                RedisKey legacyKey = CreateLegacyConnectionKey(domain, connectionId);
                RedisValue legacyData = database.StringGet(legacyKey);
                if (DeserializeLegacy(legacyData, domain, connectionId) == null)
                    return (false);
                return ((long)database.ScriptEvaluate(LegacyDeleteIfUnchangedScript, new RedisKey[] { legacyKey }, new RedisValue[] { legacyData }) == 1);
            }
            finally
            {
                _created.TryRemove(CreateOwnedKey(domain, connectionId), out _);
            }
        }

        public long Count(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (database.HashLength(CreateDomainKey(domain)));
        }

        public DrapoConnection Get(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            RedisValue data = database.HashGet(CreateDomainKey(domain), connectionId);
            if (data.IsNull)
                return (DeserializeLegacy(database.StringGet(CreateLegacyConnectionKey(domain, connectionId)), domain, connectionId));
            return (Deserialize(data));
        }

        public bool Identify(string domain, string connectionId, long identity)
        {
            IDatabase database = _connection.GetDatabase();
            RedisKey domainKey = CreateDomainKey(domain);
            DrapoConnection connection = Deserialize(database.HashGet(domainKey, connectionId));
            if (connection != null)
            {
                connection.Identity = identity;
                // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
                return ((long)database.ScriptEvaluate(HashSetIfExistsScript, new RedisKey[] { domainKey }, new RedisValue[] { connectionId, Serialize(connection) }) == 1);
            }
            // A connection of a container on an older version: update it where that container reads it.
            RedisKey legacyKey = CreateLegacyConnectionKey(domain, connectionId);
            RedisValue legacyData = database.StringGet(legacyKey);
            connection = DeserializeLegacy(legacyData, domain, connectionId);
            if (connection == null)
                return (false);
            connection.Identity = identity;
            return ((long)database.ScriptEvaluate(LegacySetIfUnchangedScript, new RedisKey[] { legacyKey }, new RedisValue[] { legacyData, Serialize(connection) }) == 1);
        }

        public List<DrapoConnection> GetAll(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (ToConnections(database.HashValues(CreateDomainKey(domain))));
        }

        public bool Check()
        {
            bool updated = false;
            Dictionary<string, bool> containers = new Dictionary<string, bool>();
            IDatabase database = _connection.GetDatabase();
            foreach (RedisValue domain in database.SetMembers(DomainsKey))
            {
                RedisKey domainKey = CreateDomainKey(domain);
                List<RedisValue> stale = new List<RedisValue>();
                ForgetGoneContainers(containers);
                foreach (HashEntry entry in database.HashGetAll(domainKey))
                {
                    DrapoConnection connection = Deserialize(entry.Value);
                    if ((connection == null) || (!this.IsAlive(connection, containers)))
                        stale.Add(entry.Name);
                }
                if ((stale.Count > 0) && (database.HashDelete(domainKey, stale.ToArray()) > 0))
                    updated = true;
            }
            return (updated);
        }
        #endregion

        #region Async
        public async Task CreateAsync(string domain, string connectionId, string containerId)
        {
            IDatabase database = _connection.GetDatabase();
            DrapoConnection connection = new DrapoConnection(connectionId, domain, containerId);
            // The domain is indexed first, so a failure never leaves a connection that Check cannot find.
            string owned = CreateOwnedKey(domain, connectionId);
            string data = Serialize(connection);
            _created[owned] = true;
            try
            {
                await database.SetAddAsync(DomainsKey, domain ?? string.Empty);
                await database.HashSetAsync(CreateDomainKey(domain), connectionId, data);
            }
            catch
            {
                _created.TryRemove(owned, out _);
                throw;
            }
        }

        public async Task<bool> RemoveAsync(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            try
            {
                if (await database.HashDeleteAsync(CreateDomainKey(domain), connectionId))
                    return (true);
                // A connection of a container on an older version.
                RedisKey legacyKey = CreateLegacyConnectionKey(domain, connectionId);
                RedisValue legacyData = await database.StringGetAsync(legacyKey);
                if (DeserializeLegacy(legacyData, domain, connectionId) == null)
                    return (false);
                return ((long)await database.ScriptEvaluateAsync(LegacyDeleteIfUnchangedScript, new RedisKey[] { legacyKey }, new RedisValue[] { legacyData }) == 1);
            }
            finally
            {
                _created.TryRemove(CreateOwnedKey(domain, connectionId), out _);
            }
        }

        public async Task<long> CountAsync(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (await database.HashLengthAsync(CreateDomainKey(domain)));
        }

        public async Task<DrapoConnection> GetAsync(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            RedisValue data = await database.HashGetAsync(CreateDomainKey(domain), connectionId);
            if (data.IsNull)
                return (DeserializeLegacy(await database.StringGetAsync(CreateLegacyConnectionKey(domain, connectionId)), domain, connectionId));
            return (Deserialize(data));
        }

        public async Task<bool> IdentifyAsync(string domain, string connectionId, long identity)
        {
            IDatabase database = _connection.GetDatabase();
            RedisKey domainKey = CreateDomainKey(domain);
            DrapoConnection connection = Deserialize(await database.HashGetAsync(domainKey, connectionId));
            if (connection != null)
            {
                connection.Identity = identity;
                // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
                return ((long)await database.ScriptEvaluateAsync(HashSetIfExistsScript, new RedisKey[] { domainKey }, new RedisValue[] { connectionId, Serialize(connection) }) == 1);
            }
            // A connection of a container on an older version: update it where that container reads it.
            RedisKey legacyKey = CreateLegacyConnectionKey(domain, connectionId);
            RedisValue legacyData = await database.StringGetAsync(legacyKey);
            connection = DeserializeLegacy(legacyData, domain, connectionId);
            if (connection == null)
                return (false);
            connection.Identity = identity;
            return ((long)await database.ScriptEvaluateAsync(LegacySetIfUnchangedScript, new RedisKey[] { legacyKey }, new RedisValue[] { legacyData, Serialize(connection) }) == 1);
        }

        public async Task<List<DrapoConnection>> GetAllAsync(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (ToConnections(await database.HashValuesAsync(CreateDomainKey(domain))));
        }

        public async Task<bool> CheckAsync()
        {
            bool updated = false;
            Dictionary<string, bool> containers = new Dictionary<string, bool>();
            IDatabase database = _connection.GetDatabase();
            foreach (RedisValue domain in await database.SetMembersAsync(DomainsKey))
            {
                RedisKey domainKey = CreateDomainKey(domain);
                List<RedisValue> stale = new List<RedisValue>();
                ForgetGoneContainers(containers);
                foreach (HashEntry entry in await database.HashGetAllAsync(domainKey))
                {
                    DrapoConnection connection = Deserialize(entry.Value);
                    if ((connection == null) || (!await this.IsAliveAsync(connection, containers)))
                        stale.Add(entry.Name);
                }
                if ((stale.Count > 0) && (await database.HashDeleteAsync(domainKey, stale.ToArray()) > 0))
                    updated = true;
            }
            return (updated);
        }
        #endregion

        /// <summary>
        /// Deletes the connections kept by versions before #731 (one string key per connection) whose container is gone.
        /// Those of live containers are left alone: a container still on the older version reads and removes them,
        /// and GetAsync, IdentifyAsync and RemoveAsync here find them by key. It scans the keyspace once, at startup,
        /// and never on the connection path. Remove it, with the legacy reads, in a later release.
        /// </summary>
        private async Task RemoveLegacyConnectionsAsync()
        {
            Dictionary<string, bool> containers = new Dictionary<string, bool>();
            IDatabase database = _connection.GetDatabase();
            foreach (System.Net.EndPoint endPoint in _connection.GetEndPoints())
            {
                IServer server = _connection.GetServer(endPoint);
                if ((!server.IsConnected) || (server.IsReplica))
                    continue;
                foreach (RedisKey key in server.Keys(database.Database, LegacyConnectionKeyPrefix + "*"))
                {
                    RedisValue data = await database.StringGetAsync(key);
                    if (data.IsNull)
                        continue;
                    ForgetGoneContainers(containers);
                    DrapoConnection connection = Deserialize(data);
                    if ((connection != null) && (await this.IsAliveAsync(connection, containers)))
                        continue;
                    // Only if unchanged, so a record an older container wrote in between is kept.
                    await database.ScriptEvaluateAsync(LegacyDeleteIfUnchangedScript, new RedisKey[] { key }, new RedisValue[] { data });
                }
            }
        }

        /// <summary>
        /// Whether the container that holds a connection is still running: a connection this process created is, without a Redis
        /// call; for any other the container must still have a pub/sub subscription.
        /// </summary>
        private bool IsAlive(DrapoConnection connection, Dictionary<string, bool> containers)
        {
            if ((connection.ConnectionId != null) && (_created.ContainsKey(CreateOwnedKey(connection.Domain, connection.ConnectionId))))
                return (true);
            return (this.IsContainerConnected(connection.ContainerId, containers));
        }

        private async Task<bool> IsAliveAsync(DrapoConnection connection, Dictionary<string, bool> containers)
        {
            if ((connection.ConnectionId != null) && (_created.ContainsKey(CreateOwnedKey(connection.Domain, connection.ConnectionId))))
                return (true);
            return (await this.IsContainerConnectedAsync(connection.ContainerId, containers));
        }

        /// <summary>
        /// A container found gone is trusted only for the records read with it (one domain hash, or one legacy key): it may
        /// restart and subscribe while the check runs, so records read later ask again. A live one stays remembered.
        /// </summary>
        private static void ForgetGoneContainers(Dictionary<string, bool> containers)
        {
            List<string> gone = new List<string>();
            foreach (KeyValuePair<string, bool> container in containers)
            {
                if (!container.Value)
                    gone.Add(container.Key);
            }
            foreach (string containerId in gone)
                containers.Remove(containerId);
        }

        private bool IsContainerConnected(string containerId, Dictionary<string, bool> containers)
        {
            // A connection without a container cannot be checked, so it is kept.
            if (string.IsNullOrEmpty(containerId))
                return (true);
            if (containers.TryGetValue(containerId, out bool connected))
                return (connected);
            connected = false;
            foreach (System.Net.EndPoint endPoint in _connection.GetEndPoints())
            {
                IServer server = _connection.GetServer(endPoint);
                RedisChannel[] channels = server.SubscriptionChannels("*" + containerId + "*");
                if ((channels != null) && (channels.Length > 0))
                {
                    connected = true;
                    break;
                }
            }
            containers[containerId] = connected;
            return (connected);
        }

        private static List<DrapoConnection> ToConnections(RedisValue[] values)
        {
            List<DrapoConnection> connections = new List<DrapoConnection>(values.Length);
            foreach (RedisValue value in values)
            {
                DrapoConnection connection = Deserialize(value);
                if (connection != null)
                    connections.Add(connection);
            }
            return (connections);
        }

        private async Task<bool> IsContainerConnectedAsync(string containerId, Dictionary<string, bool> containers)
        {
            // A connection without a container cannot be checked, so it is kept.
            if (string.IsNullOrEmpty(containerId))
                return (true);
            if (containers.TryGetValue(containerId, out bool connected))
                return (connected);
            connected = false;
            foreach (System.Net.EndPoint endPoint in _connection.GetEndPoints())
            {
                IServer server = _connection.GetServer(endPoint);
                RedisChannel[] channels = await server.SubscriptionChannelsAsync("*" + containerId + "*");
                if ((channels != null) && (channels.Length > 0))
                {
                    connected = true;
                    break;
                }
            }
            containers[containerId] = connected;
            return (connected);
        }

        /// <summary>
        /// A legacy key joins domain and connection id with '_', so it is ambiguous (domain acme_east + abc, or acme + east_abc).
        /// The record is used only when it names the requested domain and connection id.
        /// </summary>
        private static DrapoConnection DeserializeLegacy(RedisValue data, string domain, string connectionId)
        {
            DrapoConnection connection = Deserialize(data);
            if (connection == null)
                return (null);
            if ((connection.ConnectionId != connectionId) || ((connection.Domain ?? string.Empty) != (domain ?? string.Empty)))
                return (null);
            return (connection);
        }

        private static string Serialize(DrapoConnection connection)
        {
            return (JsonConvert.SerializeObject(connection));
        }

        private static DrapoConnection Deserialize(RedisValue data)
        {
            if (data.IsNullOrEmpty)
                return (null);
            try
            {
                return (JsonConvert.DeserializeObject<DrapoConnection>(data));
            }
            catch (JsonException)
            {
                // A value that is not a connection is treated as missing, so Check and the startup cleanup remove it.
                return (null);
            }
        }
    }
}
