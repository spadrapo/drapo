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
| `Create` | `SADD` + `HSET` |
| `Remove` | `HDEL` (when it misses: `GET` of the legacy key, then a script that deletes it only if unchanged) |
| `Get` | `HGET` (falls back to `GET` of the legacy key) |
| `Identify` | `HGET`, then a one-key Lua script that runs `HSET` only if the field still exists (no `WATCH`, cluster safe); when the connection is not in the hash, a script that replaces the legacy key only if unchanged |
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
For one release an upgraded container still **reads** those keys (by key, never by scan),
but never writes them. During a rolling deploy:

- An upgraded container finds a connection held by an older container: `Get` falls back
  to a single `GET` of the old key, `Identify` updates it in place, and `Remove` deletes
  it, both with one-key scripts that act only if the key still holds the record read. A legacy record is used only if it names the requested domain and
  connection id (the old key joins them with `_`, so it is ambiguous).
- At startup it scans `drapo_connection_*` **once** (never on the connection path) and
  deletes the keys whose container is no longer subscribed. Keys of live containers are
  left in place. This cleanup and the first `Check` run in the background
  (`DrapoConnectionManagerRedis.Initialization`); a failure is only traced.
- `GetAll` and `Count` read only the hashes, so on an upgraded container connections held
  by older containers are not listed.
- An **older** container does not find connections made on an upgraded one: for those
  clients, requests handled by an older container cannot `Send` to `Me`/`Others`/`Everyone`
  or `Identify`. This is accepted: it lasts only while older containers run, and their
  clients reconnect to upgraded containers when they stop.
- Old keys left by the last older container are deleted at the next start of an upgraded
  container.

The legacy handling will be removed in a later release.
