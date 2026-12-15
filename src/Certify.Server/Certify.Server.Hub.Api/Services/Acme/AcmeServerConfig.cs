using System.Collections.Concurrent;
using Certify.Models;
using Certify.Providers;
using Certify.Server.Hub.Api.Models.Acme;

namespace Certify.Server.Hub.Api.Services.Acme
{
    /// <summary>
    /// 
    /// </summary>
    public class AcmeServerConfig
    {
        // In-memory caches for performance (loaded from persistent storage)

        private static readonly ConcurrentDictionary<string, AcmeOrder> _orders = new();
        private static readonly ConcurrentDictionary<string, AcmeAuthorization> _authorizations = new();
        private static readonly ConcurrentDictionary<string, DateTime> _nonces = new();

        /// <summary>
        /// Last time an account's usage was persisted, so a client polling an order does not rewrite the account
        /// row on every request. Only used to decide whether a write is due; the stored account is the record.
        /// </summary>
        private static readonly ConcurrentDictionary<string, DateTimeOffset> _lastUsedWrites = new();

        /// <summary>
        /// Serialises EAB key claims, the hub is the single host for the ACME service so an in-process lock makes
        /// the consumed check and the consumed write one step.
        /// </summary>
        private static readonly SemaphoreSlim _eabClaimLock = new(1, 1);

        /// <summary>
        /// Id prefix under which account keys are stored, followed by the account kid.
        /// </summary>
        private const string AccountKeyIdPrefix = "key_";

        /// <summary>
        /// Id prefix under which account resources are stored, so accounts can be listed and their kid recovered.
        /// </summary>
        private const string AccountIdPrefix = "account_";

        /// <summary>
        /// Maximum age of an issued replay nonce before it is rejected.
        /// </summary>
        public static readonly TimeSpan NonceMaxAge = TimeSpan.FromHours(1);

        /// <summary>
        /// Upper bound on active replay nonces kept in memory so an unauthenticated new-nonce flood cannot grow memory unboundedly.
        /// </summary>
        internal const int MaxActiveNonces = 10_000;

        /// <summary>
        /// How many of the oldest nonces are dropped when the cache is full, so a flood pays for one eviction pass per
        /// batch rather than one per request.
        /// </summary>
        private const int NonceEvictionBatch = MaxActiveNonces / 10;

        private static readonly TimeSpan NonceSweepInterval = TimeSpan.FromMinutes(1);
        private static long _lastNonceSweepUtcTicks;

        /// <summary>
        /// How stale a recorded last-used time has to be before it is written again. Last use is reported to an
        /// operator, so minute granularity is enough and order polling does not turn into a write per request.
        /// </summary>
        public static readonly TimeSpan LastUsedWriteInterval = TimeSpan.FromMinutes(1);

        private IConfigurationStore _configStore;
        private string _acmeServerConfigPath;

        /// <summary>
        /// 
        /// </summary>
        /// <param name="configStore"></param>
        /// <param name="acmeServerConfigPath"></param>
        public AcmeServerConfig(IConfigurationStore configStore, string acmeServerConfigPath)
        {
            _configStore = configStore;
            _acmeServerConfigPath = acmeServerConfigPath;
        }

        /// <summary>
        /// Migrates legacy file-based state into the config store. Each file is removed only once all of its entries
        /// have been stored, so a failed migration is retried on the next start.
        /// </summary>
        public async Task MigrateSavedState()
        {
            await MigrateStateFile<AcmeAccount>("accounts.json", async (kid, account) =>
            {
                if (await GetAccount(kid) == null)
                {
                    await StoreAcmeAccount(kid, account);
                }
            });

            await MigrateStateFile<JsonWebKey>("account-keys.json", async (kid, key) =>
            {
                if (await GetAccountKey(kid) == null)
                {
                    await StoreAcmeAccountKey(kid, key);
                }
            });

            await MigrateStateFile<string>("consumed-eab-keys.json", async (keyId, consumed) =>
            {
                if (!await IsEabKeyConsumed(keyId))
                {
                    await StoreAcmeConsumedEabKey(keyId, consumed);
                }
            });
        }

        private async Task MigrateStateFile<T>(string fileName, Func<string, T, Task> storeItem)
        {
            var filePath = Path.Join(EnvironmentUtil.EnsuredAppDataPath(_acmeServerConfigPath), fileName);

            if (!System.IO.File.Exists(filePath))
            {
                return;
            }

            var json = await System.IO.File.ReadAllTextAsync(filePath);
            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, T>>(json);

            foreach (var item in data ?? [])
            {
                await storeItem(item.Key, item.Value);
            }

            try
            {
                System.IO.File.Delete(filePath);
            }
            catch
            {
                // best effort, migration skips entries already stored
            }
        }

        /// <summary>
        /// Stores a consumed External Account Binding (EAB) key with the specified key ID and value.
        /// </summary>
        /// <param name="keyId">The identifier of the EAB key.</param>
        /// <param name="v">The value associated with the consumed EAB key.</param>
        public async Task StoreAcmeConsumedEabKey(string keyId, string v)
        {
            await AddTypedStoreItem($"consumed_{keyId}", v);
        }

        /// <summary>
        /// Marks an EAB key as consumed unless it already was. Returns false if another registration claimed it first,
        /// so two concurrent registrations with one key cannot both succeed.
        /// </summary>
        public async Task<bool> TryClaimEabKey(string keyId)
        {
            await _eabClaimLock.WaitAsync();

            try
            {
                if (await IsEabKeyConsumed(keyId))
                {
                    return false;
                }

                await StoreAcmeConsumedEabKey(keyId, DateTime.UtcNow.ToString());
                return true;
            }
            finally
            {
                _eabClaimLock.Release();
            }
        }

        public async Task StoreAcmeAccountKey(string accountKid, JsonWebKey newAccountKey)
        {
            await AddTypedStoreItem($"{AccountKeyIdPrefix}{accountKid}", newAccountKey);
        }

        public async Task StoreAcmeAccount(string accountKid, AcmeAccount account)
        {
            await AddTypedStoreItem($"{AccountIdPrefix}{accountKid}", account);
        }

        /// <summary>
        /// Stores an order. Orders are stored on each status change, so an order expires
        /// <see cref="AcmeBackgroundTaskService.OrderMaxAge"/> after its last change rather than after it was created.
        /// </summary>
        public Task StoreAcmeOrder(string orderId, AcmeOrder orderDetails)
        {
            if (orderDetails == null)
            {
                return Task.CompletedTask;
            }

            var now = DateTime.UtcNow;

            if (orderDetails.CreatedAt == default)
            {
                orderDetails.CreatedAt = now;
            }

            orderDetails.Expires = now.Add(AcmeBackgroundTaskService.OrderMaxAge);

            _orders[orderId] = orderDetails;
            return Task.CompletedTask;
        }

        internal Task StoreAcmeAuthorization(string authId, AcmeAuthorization authorization)
        {
            _authorizations[authId] = authorization;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Returns a snapshot of all currently tracked ACME orders.
        /// </summary>
        public IReadOnlyCollection<AcmeOrder> GetAcmeOrders()
        {
            return _orders.Values.ToList();
        }

        /// <summary>
        /// Returns orders past their Expires timestamp.
        /// </summary>
        public IReadOnlyCollection<AcmeOrder> GetStaleAcmeOrders()
        {
            var now = DateTime.UtcNow;
            return _orders.Values
                .Where(o => o.Expires <= now)
                .ToList();
        }

        private async Task AddTypedStoreItem<T>(string id, T item)
        {
            var storeItem = new TypedConfigurationItem<T>(id, item);
            await _configStore.Add<TypedConfigurationItem<T>>(typeof(T).Name.ToLowerInvariant(), storeItem);
        }

        private async Task<T?> GetTypedStoreItem<T>(string id)
        {
            var result = await _configStore.Get<TypedConfigurationItem<T>>(typeof(T).Name.ToLowerInvariant(), id);

            if (result != null)
            {
                return result.GetItem();
            }
            else
            {
                return default;
            }
        }

        private async Task<List<TypedConfigurationItem<T>>> GetTypedStoreItems<T>()
        {
            return await _configStore.GetItems<TypedConfigurationItem<T>>(typeof(T).Name.ToLowerInvariant()) ?? [];
        }

        private async Task UpdateTypedStoreItem<T>(string id, T item)
        {
            var storeItem = new TypedConfigurationItem<T>(id, item);
            await _configStore.Update<TypedConfigurationItem<T>>(typeof(T).Name.ToLowerInvariant(), storeItem);
        }

        private async Task<bool> DeleteTypedStoreItem<T>(string id)
        {
            return await _configStore.Delete<TypedConfigurationItem<T>>(typeof(T).Name.ToLowerInvariant(), id);
        }

        public async Task RemoveAcmeAccountKey(string accountKid)
        {
            await DeleteTypedStoreItem<JsonWebKey>($"{AccountKeyIdPrefix}{accountKid}");
        }
        public async Task RemoveAcmeAccount(string accountKid)
        {
            _lastUsedWrites.TryRemove(accountKid, out _);
            await DeleteTypedStoreItem<AcmeAccount>($"{AccountIdPrefix}{accountKid}");
        }

        public async Task<AcmeAccount?> GetAccount(string accountKid)
        {
            return await GetTypedStoreItem<AcmeAccount>($"{AccountIdPrefix}{accountKid}");
        }

        /// <summary>
        /// All registered ACME accounts, keyed by the account url (kid) the client signs its requests with.
        /// </summary>
        public async Task<IReadOnlyCollection<KeyValuePair<string, AcmeAccount>>> GetAccounts()
        {
            var storedItems = await GetTypedStoreItems<AcmeAccount>();
            var accounts = new List<KeyValuePair<string, AcmeAccount>>();

            foreach (var storedItem in storedItems)
            {
                if (storedItem.Id?.StartsWith(AccountIdPrefix, StringComparison.Ordinal) != true)
                {
                    continue;
                }

                var account = storedItem.GetItem();

                if (account != null)
                {
                    accounts.Add(new KeyValuePair<string, AcmeAccount>(storedItem.Id[AccountIdPrefix.Length..], account));
                }
            }

            return accounts;
        }

        /// <summary>
        /// Record that an account was used to sign a request which passed validation. Writes are spaced by
        /// <see cref="LastUsedWriteInterval"/>, so a client polling an order does not rewrite the account each time.
        /// </summary>
        public async Task RecordAccountUsed(string accountKid)
        {
            if (string.IsNullOrWhiteSpace(accountKid))
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;

            if (_lastUsedWrites.TryGetValue(accountKid, out var lastWrite) && now - lastWrite < LastUsedWriteInterval)
            {
                return;
            }

            var account = await GetAccount(accountKid);

            if (account == null)
            {
                return;
            }

            account.DateLastUsed = now;
            _lastUsedWrites[accountKid] = now;

            await UpdateTypedStoreItem($"{AccountIdPrefix}{accountKid}", account);
        }
        internal async Task<JsonWebKey?> GetAccountKey(string kid)
        {
            return await GetTypedStoreItem<JsonWebKey>($"{AccountKeyIdPrefix}{kid}");
        }

        /// <summary>
        /// The account registered with the given key, matched by RFC 7638 thumbprint, or null if there is none.
        /// </summary>
        public async Task<(string AccountKid, AcmeAccount Account)?> FindAccountByKey(JsonWebKey? accountKey)
        {
            var thumbprint = JsonWebKeyThumbprint.Compute(accountKey);

            if (thumbprint == null)
            {
                return null;
            }

            foreach (var storedKey in await GetTypedStoreItems<JsonWebKey>())
            {
                if (storedKey.Id?.StartsWith(AccountKeyIdPrefix, StringComparison.Ordinal) != true
                    || JsonWebKeyThumbprint.Compute(storedKey.GetItem()) != thumbprint)
                {
                    continue;
                }

                var accountKid = storedKey.Id[AccountKeyIdPrefix.Length..];
                var account = await GetAccount(accountKid);

                if (account != null)
                {
                    return (accountKid, account);
                }
            }

            return null;
        }

        internal async Task<AcmeOrder?> GetAcmeOrder(string orderId)
        {
            _orders.TryGetValue(orderId, out var order);
            return order;
        }
        public async Task<AcmeAuthorization?> GetAcmeAuthorization(string authId)
        {
            _authorizations.TryGetValue(authId, out var auth);
            return auth;
        }
        public async Task<AcmeOrder?> GetAcmeOrderByCertificateUri(string certUri)
        {
            var order = _orders.FirstOrDefault(o => o.Value.Certificate == certUri).Value;
            return order;
        }

        /// <summary>
        /// Removes an ACME order and its associated authorizations from the in-memory cache.
        /// </summary>
        /// <param name="id">The identifier of the ACME order to remove.</param>
        public async Task RemoveAcmeOrder(string id)
        {
            var order = await GetAcmeOrder(id);
            if (order == null)
            {
                return;
            }

            var authIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var authId in order.AuthorizationIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(authId))
                {
                    authIds.Add(authId);
                }
            }

            // Authorizations on the ACME resource are URLs; extract trailing ids for cache keys.
            foreach (var authUrlOrId in order.Authorizations ?? [])
            {
                var extracted = ExtractTrailingId(authUrlOrId);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    authIds.Add(extracted);
                }
            }

            foreach (var authId in authIds)
            {
                _authorizations.TryRemove(authId, out _);
            }

            _orders.TryRemove(id, out _);
        }

        private static string? ExtractTrailingId(string? urlOrId)
        {
            if (string.IsNullOrWhiteSpace(urlOrId))
            {
                return null;
            }

            var value = urlOrId.Trim().TrimEnd('/');
            var separator = value.LastIndexOf('/');
            return separator >= 0 && separator < value.Length - 1
                ? value[(separator + 1)..]
                : value;
        }

        /// <summary>
        /// Records an issued replay nonce.
        /// </summary>
        public Task StoreAcmeNonce(string nonce, DateTime issuedAt)
        {
            var now = DateTime.UtcNow;
            var needsSweep = _nonces.Count >= MaxActiveNonces
                || now.Ticks - Interlocked.Read(ref _lastNonceSweepUtcTicks) >= NonceSweepInterval.Ticks;

            if (needsSweep)
            {
                Interlocked.Exchange(ref _lastNonceSweepUtcTicks, now.Ticks);
                var cutoff = now - NonceMaxAge;

                foreach (var kvp in _nonces)
                {
                    if (kvp.Value <= cutoff)
                    {
                        _nonces.TryRemove(kvp.Key, out _);
                    }
                }

                // If still at capacity under flood, evict a batch of the oldest entries to enforce the cap.
                if (_nonces.Count >= MaxActiveNonces)
                {
                    var excess = _nonces.Count - MaxActiveNonces + NonceEvictionBatch;
                    foreach (var oldest in _nonces.OrderBy(n => n.Value).Take(excess).Select(n => n.Key).ToList())
                    {
                        _nonces.TryRemove(oldest, out _);
                    }
                }
            }

            _nonces[nonce] = issuedAt;

            return Task.CompletedTask;
        }

        /// <summary>
        /// Atomically consumes a replay nonce. Returns true only if the nonce was previously issued,
        /// has not already been used and has not expired. Nonces are single use per RFC 8555 Section 6.5.
        /// </summary>
        public Task<bool> ConsumeAcmeNonce(string nonce)
        {
            if (string.IsNullOrEmpty(nonce) || !_nonces.TryRemove(nonce, out var issuedAt))
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(issuedAt > DateTime.UtcNow - NonceMaxAge);
        }

        internal async Task<bool> IsEabKeyConsumed(string kid)
        {
            var existing = await GetTypedStoreItem<string>($"consumed_{kid}");
            if (string.IsNullOrEmpty(existing))
            {
                return false;
            }
            else
            {
                return true;
            }
        }
    }
}
