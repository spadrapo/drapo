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
    /// The string keys of the layout before #731 (drapo_connection_&lt;domain&gt;_&lt;connectionId&gt;) are neither read nor
    /// deleted: every container must be upgraded together, and the old keys removed once (see doc/redis-backplane.md).
    /// </summary>
    public class DrapoConnectionManagerRedis : IDrapoConnectionManager
    {
        private const string ConnectionsKeyPrefix = "drapo_connections:";
        private const string DomainsKey = "drapo_connections_domains";
        // Updates a field only while it exists. One key, so it works on a cluster, and atomic without WATCH,
        // so changes to other connections of the domain never make an identify fail.
        private const string HashSetIfExistsScript = "if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then redis.call('HSET', KEYS[1], ARGV[1], ARGV[2]) return 1 end return 0";

        private readonly ConnectionMultiplexer _connection = null;
        // The connections this process created and has not removed. They are alive by definition, even before the SignalR
        // backplane subscription Check looks for is visible (the startup Check runs in the background).
        private readonly ConcurrentDictionary<string, bool> _created = new ConcurrentDictionary<string, bool>();

        /// <summary>
        /// The startup Check. It runs in the background so that resolving the manager never waits for it, and a failure is traced instead of failing the manager: it is only cleanup.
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
                return (database.HashDelete(CreateDomainKey(domain), connectionId));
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
            return (Deserialize(database.HashGet(CreateDomainKey(domain), connectionId)));
        }

        public bool Identify(string domain, string connectionId, long identity)
        {
            IDatabase database = _connection.GetDatabase();
            RedisKey domainKey = CreateDomainKey(domain);
            DrapoConnection connection = Deserialize(database.HashGet(domainKey, connectionId));
            if (connection == null)
                return (false);
            connection.Identity = identity;
            // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
            return ((long)database.ScriptEvaluate(HashSetIfExistsScript, new RedisKey[] { domainKey }, new RedisValue[] { connectionId, Serialize(connection) }) == 1);
        }

        public List<DrapoConnection> GetAll(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (ToConnections(database.HashValues(CreateDomainKey(domain))));
        }

        public bool Check()
        {
            bool updated = false;
            IDatabase database = _connection.GetDatabase();
            // Every hash is read before any container is asked about, so a container found gone is gone for every record read
            // (one PUBSUB CHANNELS per container), and a container that restarts during the check only adds records not read here.
            List<KeyValuePair<RedisKey, HashEntry[]>> domains = new List<KeyValuePair<RedisKey, HashEntry[]>>();
            foreach (RedisValue domain in database.SetMembers(DomainsKey))
            {
                RedisKey domainKey = CreateDomainKey(domain);
                domains.Add(new KeyValuePair<RedisKey, HashEntry[]>(domainKey, database.HashGetAll(domainKey)));
            }
            Dictionary<string, bool> containers = new Dictionary<string, bool>();
            foreach (KeyValuePair<RedisKey, HashEntry[]> domain in domains)
            {
                List<RedisValue> stale = new List<RedisValue>();
                foreach (HashEntry entry in domain.Value)
                {
                    DrapoConnection connection = Deserialize(entry.Value);
                    if ((connection == null) || (!this.IsAlive(connection, containers)))
                        stale.Add(entry.Name);
                }
                if ((stale.Count > 0) && (database.HashDelete(domain.Key, stale.ToArray()) > 0))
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
                return (await database.HashDeleteAsync(CreateDomainKey(domain), connectionId));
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
            return (Deserialize(await database.HashGetAsync(CreateDomainKey(domain), connectionId)));
        }

        public async Task<bool> IdentifyAsync(string domain, string connectionId, long identity)
        {
            IDatabase database = _connection.GetDatabase();
            RedisKey domainKey = CreateDomainKey(domain);
            DrapoConnection connection = Deserialize(await database.HashGetAsync(domainKey, connectionId));
            if (connection == null)
                return (false);
            connection.Identity = identity;
            // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
            return ((long)await database.ScriptEvaluateAsync(HashSetIfExistsScript, new RedisKey[] { domainKey }, new RedisValue[] { connectionId, Serialize(connection) }) == 1);
        }

        public async Task<List<DrapoConnection>> GetAllAsync(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            return (ToConnections(await database.HashValuesAsync(CreateDomainKey(domain))));
        }

        public async Task<bool> CheckAsync()
        {
            bool updated = false;
            IDatabase database = _connection.GetDatabase();
            // Every hash is read before any container is asked about: see Check.
            List<KeyValuePair<RedisKey, HashEntry[]>> domains = new List<KeyValuePair<RedisKey, HashEntry[]>>();
            foreach (RedisValue domain in await database.SetMembersAsync(DomainsKey))
            {
                RedisKey domainKey = CreateDomainKey(domain);
                domains.Add(new KeyValuePair<RedisKey, HashEntry[]>(domainKey, await database.HashGetAllAsync(domainKey)));
            }
            Dictionary<string, bool> containers = new Dictionary<string, bool>();
            foreach (KeyValuePair<RedisKey, HashEntry[]> domain in domains)
            {
                List<RedisValue> stale = new List<RedisValue>();
                foreach (HashEntry entry in domain.Value)
                {
                    DrapoConnection connection = Deserialize(entry.Value);
                    if ((connection == null) || (!await this.IsAliveAsync(connection, containers)))
                        stale.Add(entry.Name);
                }
                if ((stale.Count > 0) && (await database.HashDeleteAsync(domain.Key, stale.ToArray()) > 0))
                    updated = true;
            }
            return (updated);
        }
        #endregion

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
            try
            {
                return (JsonConvert.DeserializeObject<DrapoConnection>(data));
            }
            catch (JsonException)
            {
                // A value that is not a connection is treated as missing, so Check removes it.
                return (null);
            }
        }
    }
}
