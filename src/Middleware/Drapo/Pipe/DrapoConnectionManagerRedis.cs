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
        // reading and writing it during a rolling deploy, so it is still read here; remove it in a later release.
        private const string LegacyConnectionKeyPrefix = "drapo_connection_";
        // Updates a field only while it exists. One key, so it works on a cluster, and atomic without WATCH,
        // so changes to other connections of the domain never make an identify fail.
        private const string HashSetIfExistsScript = "if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then redis.call('HSET', KEYS[1], ARGV[1], ARGV[2]) return 1 end return 0";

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
                await this.CheckAsync();
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"Drapo: the startup cleanup of the Redis pipe connections failed: {exception.Message}");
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

        #region Sync
        // The sync members use the sync Redis API, which is completed by the multiplexer itself and needs no thread-pool
        // thread, so they never block one thread while waiting for another.
        public void Create(string domain, string connectionId, string containerId)
        {
            IDatabase database = _connection.GetDatabase();
            DrapoConnection connection = new DrapoConnection(connectionId, domain, containerId);
            _created[connectionId] = true;
            try
            {
                database.SetAdd(DomainsKey, domain ?? string.Empty);
                database.HashSet(CreateDomainKey(domain), connectionId, Serialize(connection));
            }
            catch
            {
                _created.TryRemove(connectionId, out _);
                throw;
            }
        }

        public bool Remove(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            bool removed = database.HashDelete(CreateDomainKey(domain), connectionId);
            _created.TryRemove(connectionId, out _);
            bool removedLegacy = database.KeyDelete(CreateLegacyConnectionKey(domain, connectionId));
            return (removed || removedLegacy);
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
                data = database.StringGet(CreateLegacyConnectionKey(domain, connectionId));
            return (Deserialize(data));
        }

        public bool Identify(string domain, string connectionId, long identity)
        {
            DrapoConnection connection = this.Get(domain, connectionId);
            if (connection == null)
                return (false);
            connection.Identity = identity;
            IDatabase database = _connection.GetDatabase();
            string data = Serialize(connection);
            RedisResult updated = database.ScriptEvaluate(HashSetIfExistsScript, new RedisKey[] { CreateDomainKey(domain) }, new RedisValue[] { connectionId, data });
            if ((long)updated == 1)
                return (true);
            return (database.StringSet(CreateLegacyConnectionKey(domain, connectionId), data, null, When.Exists));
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
            _created[connectionId] = true;
            try
            {
                await database.SetAddAsync(DomainsKey, domain ?? string.Empty);
                await database.HashSetAsync(CreateDomainKey(domain), connectionId, Serialize(connection));
            }
            catch
            {
                _created.TryRemove(connectionId, out _);
                throw;
            }
        }

        public async Task<bool> RemoveAsync(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            Task<bool> removed = database.HashDeleteAsync(CreateDomainKey(domain), connectionId);
            Task<bool> removedLegacy = database.KeyDeleteAsync(CreateLegacyConnectionKey(domain, connectionId));
            await Task.WhenAll(removed, removedLegacy);
            _created.TryRemove(connectionId, out _);
            return (removed.Result || removedLegacy.Result);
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
                data = await database.StringGetAsync(CreateLegacyConnectionKey(domain, connectionId));
            return (Deserialize(data));
        }

        public async Task<bool> IdentifyAsync(string domain, string connectionId, long identity)
        {
            DrapoConnection connection = await this.GetAsync(domain, connectionId);
            if (connection == null)
                return (false);
            connection.Identity = identity;
            IDatabase database = _connection.GetDatabase();
            string data = Serialize(connection);
            // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
            RedisResult updated = await database.ScriptEvaluateAsync(HashSetIfExistsScript, new RedisKey[] { CreateDomainKey(domain) }, new RedisValue[] { connectionId, data });
            if ((long)updated == 1)
                return (true);
            // A connection of a container on an older version: update it where that container reads it (SET XX, one key).
            return (await database.StringSetAsync(CreateLegacyConnectionKey(domain, connectionId), data, null, When.Exists));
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
                    DrapoConnection connection = Deserialize(await database.StringGetAsync(key));
                    if ((connection != null) && (await this.IsAliveAsync(connection, containers)))
                        continue;
                    await database.KeyDeleteAsync(key);
                }
            }
        }

        /// <summary>
        /// Whether the container that holds a connection is still running: a connection this process created is, without a Redis
        /// call; for any other the container must still have a pub/sub subscription.
        /// </summary>
        private bool IsAlive(DrapoConnection connection, Dictionary<string, bool> containers)
        {
            if ((connection.ConnectionId != null) && (_created.ContainsKey(connection.ConnectionId)))
                return (true);
            return (this.IsContainerConnected(connection.ContainerId, containers));
        }

        private async Task<bool> IsAliveAsync(DrapoConnection connection, Dictionary<string, bool> containers)
        {
            if ((connection.ConnectionId != null) && (_created.ContainsKey(connection.ConnectionId)))
                return (true);
            return (await this.IsContainerConnectedAsync(connection.ContainerId, containers));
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

        private static string Serialize(DrapoConnection connection)
        {
            return (JsonConvert.SerializeObject(connection));
        }

        private static DrapoConnection Deserialize(RedisValue data)
        {
            if (data.IsNullOrEmpty)
                return (null);
            return (JsonConvert.DeserializeObject<DrapoConnection>(data));
        }
    }
}
