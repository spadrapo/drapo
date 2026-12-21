using Newtonsoft.Json;
using NUnit.Framework;
using StackExchange.Redis;
using Sysphera.Middleware.Drapo;
using Sysphera.Middleware.Drapo.Pipe;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace WebDrapo.Test
{
    /// <summary>
    /// Verifies the pipe connection managers. Runs in process; it does not need a WebDrapo instance.
    /// The Redis tests run only when the DRAPO_TEST_REDIS environment variable names a disposable Redis (for example
    /// localhost:6379), and are ignored otherwise: they clean up every Drapo connection in that database and read the
    /// server-wide command statistics.
    /// </summary>
    [TestFixture]
    public class DrapoConnectionManagerTest
    {
        #region Helpers
        private ConnectionMultiplexer _redis;
        private readonly List<string> _domains = new List<string>();

        private static string GetRedisConfiguration()
        {
            string configuration = Environment.GetEnvironmentVariable("DRAPO_TEST_REDIS");
            return (configuration);
        }

        [OneTimeSetUp]
        public void ConnectRedis()
        {
            if (string.IsNullOrEmpty(GetRedisConfiguration()))
                return;
            try
            {
                _redis = ConnectionMultiplexer.Connect(GetRedisConfiguration() + ",abortConnect=false,connectTimeout=1000,allowAdmin=true");
            }
            catch (RedisException)
            {
                _redis = null;
            }
        }

        [OneTimeTearDown]
        public void DisconnectRedis()
        {
            _redis?.Dispose();
        }

        [TearDown]
        public void RemoveDomains()
        {
            if ((_redis == null) || (!_redis.IsConnected))
                return;
            IDatabase database = _redis.GetDatabase();
            IServer server = _redis.GetServer(_redis.GetEndPoints()[0]);
            foreach (string domain in _domains)
            {
                database.KeyDelete("drapo_connections:" + domain);
                database.SetRemove("drapo_connections_domains", domain);
                foreach (RedisKey key in server.Keys(database.Database, "drapo_connection_" + domain + "_*"))
                    database.KeyDelete(key);
            }
            _domains.Clear();
        }

        private IDatabase GetDatabase()
        {
            if ((_redis == null) || (!_redis.IsConnected))
                Assert.Ignore("No Redis answered; set DRAPO_TEST_REDIS to a disposable Redis to run the Redis connection manager tests.");
            return (_redis.GetDatabase());
        }

        private DrapoConnectionManagerRedis CreateRedisManager()
        {
            GetDatabase();
            DrapoMiddlewareOptions options = new DrapoMiddlewareOptions();
            options.BackplaneRedis = GetRedisConfiguration();
            DrapoConnectionManagerRedis manager = new DrapoConnectionManagerRedis(options);
            // The startup cleanup runs in the background; wait for it so it does not race the test.
            Assert.That(manager.Initialization.Wait(TimeSpan.FromSeconds(10)), Is.True);
            return (manager);
        }

        private string CreateDomain(string name)
        {
            string domain = name + Guid.NewGuid().ToString("N").Substring(0, 8);
            _domains.Add(domain);
            _domains.Add(domain + "2");
            return (domain);
        }

        private long GetCommandCalls(string command)
        {
            IServer server = _redis.GetServer(_redis.GetEndPoints()[0]);
            foreach (IGrouping<string, KeyValuePair<string, string>> group in server.Info("commandstats"))
            {
                foreach (KeyValuePair<string, string> pair in group)
                {
                    if (pair.Key != "cmdstat_" + command)
                        continue;
                    string calls = pair.Value.Split(',').First(p => p.StartsWith("calls=")).Substring("calls=".Length);
                    return (long.Parse(calls));
                }
            }
            return (0);
        }

        private static async Task AssertPrefixDomainsAreApart(IDrapoConnectionManager manager, string domain)
        {
            string domainLonger = domain + "2";
            await manager.CreateAsync(domain, "connection1", null);
            await manager.CreateAsync(domainLonger, "connection2", null);
            await manager.CreateAsync(domainLonger, "connection3", null);
            Assert.That((await manager.GetAllAsync(domain)).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection1" }));
            Assert.That(await manager.CountAsync(domain), Is.EqualTo(1));
            Assert.That(manager.Count(domain), Is.EqualTo(1));
            Assert.That(manager.GetAll(domain).Count, Is.EqualTo(1));
            Assert.That((await manager.GetAllAsync(domainLonger)).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection2", "connection3" }));
            Assert.That(await manager.CountAsync(domainLonger), Is.EqualTo(2));
        }
        #endregion

        #region Single
        [TestCase]
        public async Task SingleCreateGetRemoveTest()
        {
            IDrapoConnectionManager manager = new DrapoConnectionManagerSingle();
            await manager.CreateAsync("acme", "connection1", "container1");
            DrapoConnection connection = await manager.GetAsync("acme", "connection1");
            Assert.That(connection.Domain, Is.EqualTo("acme"));
            Assert.That(connection.ContainerId, Is.EqualTo("container1"));
            Assert.That(await manager.IdentifyAsync("acme", "connection1", 7), Is.True);
            Assert.That(manager.Get("acme", "connection1").Identity, Is.EqualTo(7));
            Assert.That(await manager.RemoveAsync("acme", "connection1"), Is.True);
            Assert.That(await manager.GetAsync("acme", "connection1"), Is.Null);
            Assert.That(await manager.IdentifyAsync("acme", "connection1", 8), Is.False);
            Assert.That(await manager.CheckAsync(), Is.False);
        }

        [TestCase]
        public async Task SinglePrefixDomainsTest()
        {
            await AssertPrefixDomainsAreApart(new DrapoConnectionManagerSingle(), "acme");
        }
        #endregion

        #region Redis
        [TestCase]
        public async Task RedisCreateGetRemoveTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            string domain = CreateDomain("acme");
            DateTime before = DateTime.Now;
            await manager.CreateAsync(domain, "connection1", null);
            await Task.Delay(50);
            DrapoConnection connection = await manager.GetAsync(domain, "connection1");
            Assert.That(connection.ConnectionId, Is.EqualTo("connection1"));
            // Start is the creation time, not the time it was read back.
            Assert.That(connection.Start, Is.InRange(before, before.AddMilliseconds(40)));
            Assert.That(connection.Domain, Is.EqualTo(domain));
            Assert.That(manager.Get(domain, "connection1"), Is.Not.Null);
            Assert.That(await manager.GetAsync(domain + "2", "connection1"), Is.Null);
            Assert.That(await manager.RemoveAsync(domain, "connection1"), Is.True);
            Assert.That(await manager.GetAsync(domain, "connection1"), Is.Null);
            Assert.That(await manager.RemoveAsync(domain, "connection1"), Is.False);
            Assert.That(await manager.CountAsync(domain), Is.EqualTo(0));
        }

        [TestCase]
        public async Task RedisPrefixDomainsTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            await AssertPrefixDomainsAreApart(manager, CreateDomain("acme"));
        }

        [TestCase]
        public async Task RedisIdentifyTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            string domain = CreateDomain("acme");
            await manager.CreateAsync(domain, "connection1", null);
            Assert.That(await manager.IdentifyAsync(domain, "connection1", 42), Is.True);
            Assert.That((await manager.GetAsync(domain, "connection1")).Identity, Is.EqualTo(42));
            // Only the hash is written; the earlier layout is read, never written, by an upgraded container.
            IDatabase database = GetDatabase();
            Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection1"), Is.False);
            Assert.That((await manager.GetAllAsync(domain)).Single().Identity, Is.EqualTo(42));
            await manager.RemoveAsync(domain, "connection1");
            Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection1"), Is.False);
            Assert.That(await manager.IdentifyAsync(domain, "connection1", 43), Is.False);
            Assert.That(await manager.GetAsync(domain, "connection1"), Is.Null);
        }

        [TestCase]
        public async Task RedisSyncTest()
        {
            // The sync members use the sync Redis API; they must behave like the async ones.
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            IDatabase database = GetDatabase();
            string domain = CreateDomain("acme");
            string containerGone = "container-gone-" + Guid.NewGuid().ToString("N");
            manager.Create(domain, "connection1", null);
            // Created by another container (another manager), which is gone.
            CreateRedisManager().Create(domain, "connection2", containerGone);
            manager.Create(domain + "2", "connection3", null);
            Assert.That(manager.Get(domain, "connection1").ConnectionId, Is.EqualTo("connection1"));
            Assert.That(manager.Count(domain), Is.EqualTo(2));
            Assert.That(manager.GetAll(domain).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection1", "connection2" }));
            Assert.That(manager.Identify(domain, "connection1", 9), Is.True);
            Assert.That((await manager.GetAsync(domain, "connection1")).Identity, Is.EqualTo(9));
            Assert.That(manager.Check(), Is.True);
            Assert.That(manager.GetAll(domain).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection1" }));
            Assert.That(manager.Remove(domain, "connection1"), Is.True);
            Assert.That(manager.Get(domain, "connection1"), Is.Null);
            Assert.That(manager.Identify(domain, "connection1", 10), Is.False);
            Assert.That(manager.Count(domain), Is.EqualTo(0));
            // Legacy key of a container on the older version.
            await database.StringSetAsync($"drapo_connection_{domain}_connection4", JsonConvert.SerializeObject(new DrapoConnection("connection4", domain, null)));
            Assert.That(manager.Get(domain, "connection4").ConnectionId, Is.EqualTo("connection4"));
            Assert.That(manager.Identify(domain, "connection4", 11), Is.True);
            Assert.That(JsonConvert.DeserializeObject<DrapoConnection>(await database.StringGetAsync($"drapo_connection_{domain}_connection4")).Identity, Is.EqualTo(11));
            Assert.That(manager.Remove(domain, "connection4"), Is.True);
            Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection4"), Is.False);
        }

        [TestCase]
        public async Task RedisIdentifyConcurrentTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            // A second manager has its own Redis connection, like another container.
            DrapoConnectionManagerRedis managerOther = CreateRedisManager();
            string domain = CreateDomain("acme");
            await manager.CreateAsync(domain, "connection0", null);
            // Other connections of the same domain change while it is identified; the identify still lands.
            List<Task> tasks = new List<Task>();
            for (int i = 1; i <= 200; i++)
            {
                tasks.Add(managerOther.CreateAsync(domain, "connection" + i, null));
                tasks.Add(manager.IdentifyAsync(domain, "connection0", i).ContinueWith(t => Assert.That(t.Result, Is.True)));
            }
            await Task.WhenAll(tasks);
            Assert.That(await manager.CountAsync(domain), Is.EqualTo(201));
        }

        [TestCase]
        public async Task RedisConnectionPathDoesNotScanTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            string domain = CreateDomain("acme");
            long scans = GetCommandCalls("scan") + GetCommandCalls("keys");
            await manager.CreateAsync(domain, "connection1", null);
            await manager.GetAsync(domain, "connection1");
            await manager.IdentifyAsync(domain, "connection1", 1);
            await manager.GetAllAsync(domain);
            await manager.CountAsync(domain);
            manager.GetAll(domain);
            manager.Count(domain);
            await manager.CheckAsync();
            await manager.RemoveAsync(domain, "connection1");
            Assert.That(GetCommandCalls("scan") + GetCommandCalls("keys"), Is.EqualTo(scans));
        }

        [TestCase]
        public async Task RedisCheckTest()
        {
            DrapoConnectionManagerRedis manager = CreateRedisManager();
            IDatabase database = GetDatabase();
            string domain = CreateDomain("acme");
            string containerAlive = "container-alive-" + Guid.NewGuid().ToString("N");
            string containerGone = "container-gone-" + Guid.NewGuid().ToString("N");
            ISubscriber subscriber = _redis.GetSubscriber();
            RedisChannel channel = new RedisChannel("drapo-test-" + containerAlive, RedisChannel.PatternMode.Literal);
            await subscriber.SubscribeAsync(channel, (c, v) => { });
            try
            {
                await manager.CreateAsync(domain, "connection1", containerAlive);
                // Created by another container (another manager), which is gone.
                await CreateRedisManager().CreateAsync(domain, "connection2", containerGone);
                await manager.CreateAsync(domain, "connection3", null);
                Assert.That(await manager.CheckAsync(), Is.True);
                Assert.That((await manager.GetAllAsync(domain)).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection1", "connection3" }));
                Assert.That(manager.Check(), Is.False);
                // A connection this process created is kept even before a subscription names its container (the startup Check
                // runs in the background), and one this process did not create is checked by its container's subscription.
                string containerPending = "container-pending-" + Guid.NewGuid().ToString("N");
                await manager.CreateAsync(domain, "connection4", containerPending);
                await database.HashSetAsync("drapo_connections:" + domain, "connection5", JsonConvert.SerializeObject(new DrapoConnection("connection5", domain, containerPending)));
                Assert.That(await manager.CheckAsync(), Is.True);
                Assert.That(manager.Check(), Is.False);
                Assert.That(await manager.GetAsync(domain, "connection4"), Is.Not.Null);
                // Removing the same connection id in another domain does not drop this one.
                Assert.That(await manager.RemoveAsync(domain + "2", "connection4"), Is.False);
                Assert.That(await manager.CheckAsync(), Is.False);
                Assert.That(await manager.GetAsync(domain, "connection4"), Is.Not.Null);
                // A value that is not a connection is removed instead of failing Check.
                await database.HashSetAsync("drapo_connections:" + domain, "connection6", "not json");
                Assert.That(await manager.CheckAsync(), Is.True);
                Assert.That((await manager.GetAllAsync(domain)).Select(c => c.ConnectionId), Is.EquivalentTo(new[] { "connection1", "connection3", "connection4" }));
                Assert.That(await manager.GetAsync(domain, "connection5"), Is.Null);
            }
            finally
            {
                await subscriber.UnsubscribeAsync(channel);
            }
        }

        [TestCase]
        public async Task RedisLegacyConnectionsTest()
        {
            IDatabase database = GetDatabase();
            string domain = CreateDomain("acme");
            string containerAlive = "container-alive-" + Guid.NewGuid().ToString("N");
            string containerGone = "container-gone-" + Guid.NewGuid().ToString("N");
            ISubscriber subscriber = _redis.GetSubscriber();
            RedisChannel channel = new RedisChannel("drapo-test-" + containerAlive, RedisChannel.PatternMode.Literal);
            await subscriber.SubscribeAsync(channel, (c, v) => { });
            try
            {
                // Keys written by versions before #731: at startup those of a gone container are dropped, those of a live one are kept,
                // because a container still on the older version reads them during a rolling deploy.
                await database.StringSetAsync($"drapo_connection_{domain}_connection1", JsonConvert.SerializeObject(new DrapoConnection("connection1", domain, containerAlive)));
                await database.StringSetAsync($"drapo_connection_{domain}_connection2", JsonConvert.SerializeObject(new DrapoConnection("connection2", domain, containerGone)));
                DrapoConnectionManagerRedis manager = CreateRedisManager();
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection1"), Is.True);
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection2"), Is.False);
                Assert.That(await manager.CountAsync(domain), Is.EqualTo(0));
                // Get finds a legacy connection by key, and Identify updates it where the older container reads it.
                Assert.That((await manager.GetAsync(domain, "connection1")).ConnectionId, Is.EqualTo("connection1"));
                Assert.That(await manager.IdentifyAsync(domain, "connection1", 5), Is.True);
                DrapoConnection legacy = JsonConvert.DeserializeObject<DrapoConnection>(await database.StringGetAsync($"drapo_connection_{domain}_connection1"));
                Assert.That(legacy.Identity, Is.EqualTo(5));
                Assert.That((await manager.GetAsync(domain, "connection1")).Identity, Is.EqualTo(5));
                Assert.That(await manager.CountAsync(domain), Is.EqualTo(0));
                // Identify does not bring back a legacy connection that is gone.
                Assert.That(await manager.IdentifyAsync(domain, "connection2", 6), Is.False);
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection2"), Is.False);
                Assert.That(await manager.RemoveAsync(domain, "connection1"), Is.True);
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection1"), Is.False);
                // A legacy key is ambiguous (domain + '_' + id): a record that names another domain or id is not used.
                await database.StringSetAsync($"drapo_connection_{domain}_east_connection7", JsonConvert.SerializeObject(new DrapoConnection("connection7", domain + "_east", containerAlive)));
                Assert.That(await manager.GetAsync(domain, "east_connection7"), Is.Null);
                Assert.That(await manager.IdentifyAsync(domain, "east_connection7", 7), Is.False);
                Assert.That(await manager.RemoveAsync(domain, "east_connection7"), Is.False);
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_east_connection7"), Is.True);
                await database.KeyDeleteAsync($"drapo_connection_{domain}_east_connection7");
                // Remove deletes a legacy key too.
                await database.StringSetAsync($"drapo_connection_{domain}_connection4", JsonConvert.SerializeObject(new DrapoConnection("connection4", domain, containerAlive)));
                Assert.That(await manager.RemoveAsync(domain, "connection4"), Is.True);
                Assert.That(await database.KeyExistsAsync($"drapo_connection_{domain}_connection4"), Is.False);
            }
            finally
            {
                await subscriber.UnsubscribeAsync(channel);
            }
        }
        #endregion
    }
}
