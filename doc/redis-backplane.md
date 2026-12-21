# Pipe connections with a Redis backplane

When `DrapoMiddlewareOptions.BackplaneRedis` is set, Drapo registers
`DrapoConnectionManagerRedis` as the `IDrapoConnectionManager`, so every container behind
the backplane sees the pipe (SignalR) connections. Without it, `DrapoConnectionManagerSingle`
keeps them in memory.

## Layout in Redis

| Key | Type | Content |
|-----|------|---------|
| `drapo_connections:<domain>` | hash | field = connection id, value = serialized `DrapoConnection` |
| `drapo_connections_domains` | set | the domains that have (or had) connections |

| Operation | Redis commands |
|-----------|----------------|
| `Create` | `HSET` + `SADD` |
| `Remove` | `HDEL` (+ `DEL` of the legacy key) |
| `Get` | `HGET` (falls back to `GET` of the legacy key) |
| `Identify` | `HGET`, then a one-key Lua script that runs `HSET` only if the field still exists (no `WATCH`, cluster safe); for a legacy connection, `SET … XX` on its key |
| `GetAll` | `HVALS` |
| `Count` | `HLEN` |
| `Check` | `SMEMBERS`, then per domain `HGETALL` + `HDEL` of the connections whose container no longer has a pub/sub subscription |

Nothing on the connection path scans the keyspace, and a domain never sees the
connections of another domain that starts with the same text (`acme` and `acme2`).

Every operation has an async version (`CreateAsync`, `GetAllAsync`, …) on
`IDrapoConnectionManager`; the hub and `DrapoPlumber` use them, and
`IDrapoPlumber.CheckConnectionsAsync` is the async form of `CheckConnections`. The async
members have default implementations that call the sync ones, so a custom
`IDrapoConnectionManager` written before them still compiles and works.

## Migration from the earlier layout

Versions before [#731](https://github.com/spadrapo/drapo/issues/731) kept one string key
per connection (`drapo_connection_<domain>_<connectionId>`) and found them with `SCAN`.
For one release the Redis manager still handles those keys, without moving them, because
containers still on the older version read and write them during a rolling deploy:

- At startup it scans `drapo_connection_*` **once** (never on the connection path) and
  deletes the keys whose container is no longer subscribed. This cleanup and the first
  `Check` run in the background (`DrapoConnectionManagerRedis.Initialization`), so
  resolving the manager never waits for them, and a failure is only traced. Keys of live containers are
  left in place.
- `Get` falls back to a single `GET` of the old key, `Identify` updates the old key in
  place (`SET … XX`), and `Remove` deletes it too.
- `GetAll` and `Count` read only the hashes, so connections held by old containers are
  not listed until those clients reconnect to an upgraded container (which happens when
  the old container stops). Broadcasts through SignalR groups are not affected.
- Old keys left by the last old container are deleted at the next start of an upgraded
  container.

The legacy handling will be removed in a later release.
