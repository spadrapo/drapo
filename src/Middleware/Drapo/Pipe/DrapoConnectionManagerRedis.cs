using Newtonsoft.Json;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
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
        // Layout before #731: one string key per connection, found with SCAN. Read only to migrate it; remove in a later release.
        private const string LegacyConnectionKeyPrefix = "drapo_connection_";

        private readonly ConnectionMultiplexer _connection = null;

        public DrapoConnectionManagerRedis(DrapoMiddlewareOptions options)
        {
            _connection = ConnectionMultiplexer.Connect(options.BackplaneRedis);
            this.MigrateLegacyConnectionsAsync().GetAwaiter().GetResult();
            this.CheckAsync().GetAwaiter().GetResult();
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
        public void Create(string domain, string connectionId, string containerId)
        {
            this.CreateAsync(domain, connectionId, containerId).GetAwaiter().GetResult();
        }

        public bool Remove(string domain, string connectionId)
        {
            return (this.RemoveAsync(domain, connectionId).GetAwaiter().GetResult());
        }

        public long Count(string domain)
        {
            return (this.CountAsync(domain).GetAwaiter().GetResult());
        }

        public DrapoConnection Get(string domain, string connectionId)
        {
            return (this.GetAsync(domain, connectionId).GetAwaiter().GetResult());
        }

        public bool Identify(string domain, string connectionId, long identity)
        {
            return (this.IdentifyAsync(domain, connectionId, identity).GetAwaiter().GetResult());
        }

        public List<DrapoConnection> GetAll(string domain)
        {
            return (this.GetAllAsync(domain).GetAwaiter().GetResult());
        }

        public bool Check()
        {
            return (this.CheckAsync().GetAwaiter().GetResult());
        }
        #endregion

        #region Async
        public async Task CreateAsync(string domain, string connectionId, string containerId)
        {
            IDatabase database = _connection.GetDatabase();
            DrapoConnection connection = new DrapoConnection(connectionId, domain, containerId);
            Task set = database.HashSetAsync(CreateDomainKey(domain), connectionId, Serialize(connection));
            Task add = database.SetAddAsync(DomainsKey, domain ?? string.Empty);
            await Task.WhenAll(set, add);
        }

        public async Task<bool> RemoveAsync(string domain, string connectionId)
        {
            IDatabase database = _connection.GetDatabase();
            Task<bool> removed = database.HashDeleteAsync(CreateDomainKey(domain), connectionId);
            Task<bool> removedLegacy = database.KeyDeleteAsync(CreateLegacyConnectionKey(domain, connectionId));
            await Task.WhenAll(removed, removedLegacy);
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
            RedisKey domainKey = CreateDomainKey(domain);
            RedisKey legacyKey = CreateLegacyConnectionKey(domain, connectionId);
            // Write only while the connection is still known, so an identify that races a disconnect does not bring it back.
            ITransaction transaction = database.CreateTransaction();
            transaction.AddCondition(Condition.HashExists(domainKey, connectionId));
            _ = transaction.HashSetAsync(domainKey, connectionId, Serialize(connection));
            if (await transaction.ExecuteAsync())
                return (true);
            ITransaction transactionLegacy = database.CreateTransaction();
            transactionLegacy.AddCondition(Condition.KeyExists(legacyKey));
            _ = transactionLegacy.HashSetAsync(domainKey, connectionId, Serialize(connection));
            _ = transactionLegacy.SetAddAsync(DomainsKey, domain ?? string.Empty);
            _ = transactionLegacy.KeyDeleteAsync(legacyKey);
            return (await transactionLegacy.ExecuteAsync());
        }

        public async Task<List<DrapoConnection>> GetAllAsync(string domain)
        {
            IDatabase database = _connection.GetDatabase();
            RedisValue[] values = await database.HashValuesAsync(CreateDomainKey(domain));
            List<DrapoConnection> connections = new List<DrapoConnection>(values.Length);
            foreach (RedisValue value in values)
            {
                DrapoConnection connection = Deserialize(value);
                if (connection != null)
                    connections.Add(connection);
            }
            return (connections);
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
                    if ((connection == null) || (!await this.IsContainerConnectedAsync(connection.ContainerId, containers)))
                        stale.Add(entry.Name);
                }
                if ((stale.Count > 0) && (await database.HashDeleteAsync(domainKey, stale.ToArray()) > 0))
                    updated = true;
            }
            return (updated);
        }
        #endregion

        /// <summary>
        /// Moves the connections kept by versions before #731 (one string key per connection) into the per-domain hashes,
        /// and drops those of containers that are gone. It scans the keyspace once, at startup, and never on the connection path.
        /// Remove it, with the legacy reads in GetAsync, IdentifyAsync and RemoveAsync, in a later release.
        /// </summary>
        private async Task MigrateLegacyConnectionsAsync()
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
                    DrapoConnection connection = Deserialize(data);
                    if ((connection != null) && (connection.ConnectionId != null) && (await this.IsContainerConnectedAsync(connection.ContainerId, containers)))
                    {
                        await database.HashSetAsync(CreateDomainKey(connection.Domain), connection.ConnectionId, data);
                        await database.SetAddAsync(DomainsKey, connection.Domain ?? string.Empty);
                    }
                    await database.KeyDeleteAsync(key);
                }
            }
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
