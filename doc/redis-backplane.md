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
| `Remove` | `HDEL` |
| `Get` | `HGET` |
| `Identify` | `HGET`, then a one-key Lua script that runs `HSET` only if the field still exists (no `WATCH`, cluster safe) |
| `GetAll` | `HVALS` |
| `Count` | `HLEN` |
| `Check` | `SMEMBERS`, then per domain `HGETALL` + `HDEL` of the connections whose container no longer has a pub/sub subscription; it also runs once in the background at startup (`DrapoConnectionManagerRedis.Initialization`), and a failure there is only traced |

Nothing on the connection path scans the keyspace, and a domain never sees the
connections of another domain that starts with the same text (`acme` and `acme2`).

Every operation has an async version (`CreateAsync`, `GetAllAsync`, …) on
`IDrapoConnectionManager`; the hub and `DrapoPlumber` use them, and
`IDrapoPlumber.CheckConnectionsAsync` is the async form of `CheckConnections`. The async
members have default implementations that call the sync ones, so a custom
`IDrapoConnectionManager` written before them still compiles and works.

## Upgrading from the earlier layout

Versions before [#731](https://github.com/spadrapo/drapo/issues/731) kept one string key
per connection (`drapo_connection_<domain>_<connectionId>`) and found them with `SCAN`.
This version neither reads nor deletes those keys, so it never scans the keyspace, not even
at startup.

- **Upgrade every container together.** An upgraded container does not see connections made
  on an older one, and an older one does not see those made on an upgraded one, so during a
  rolling deploy `Send` to `Me`/`Others`/`Everyone` and `Identify` can miss clients. Clients
  reconnect on their own when their container stops.
- **Delete the old keys once** after every container runs the new version (they have no
  expiry, so they stay otherwise). `UNLINK` frees them in the background:

  ```bash
  redis-cli --scan --pattern 'drapo_connection_*' | xargs -r -n 500 redis-cli unlink
  ```

  On a cluster, run it once per primary and delete one key per command, because keys of
  different slots cannot go in one `UNLINK`:

  ```bash
  redis-cli -h <primary> --scan --pattern 'drapo_connection_*' | xargs -r -n 1 redis-cli -c -h <primary> unlink
  ```
