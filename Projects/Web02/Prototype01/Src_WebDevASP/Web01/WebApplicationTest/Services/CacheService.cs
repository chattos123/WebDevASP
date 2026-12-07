using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Memory;

namespace WebApplicationTest.Services
{
    // Cache-aside caching using IMemoryCache. The interface lets us swap in
    // Redis later without changing calling code.
    public interface ICacheService
    {
        Task<T> GetOrCreateAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory);
        void Remove(string key);
        void RemoveByPrefix(string prefix);
        CacheStats GetStats();
    }

    // Snapshot of cache hits, misses and hit ratio.
    public record CacheStats(long Hits, long Misses, double HitRatio);

    public class CacheService : ICacheService
    {
        // Metrics are published via System.Diagnostics.Metrics so they can be
        // scraped by OpenTelemetry/Prometheus later without code changes.
        private static readonly Meter Meter = new("WebApplicationTest.Cache");
        private static readonly Counter<long> HitCounter = Meter.CreateCounter<long>("cache.hits");
        private static readonly Counter<long> MissCounter = Meter.CreateCounter<long>("cache.misses");

        private long _hits;
        private long _misses;

        private readonly IMemoryCache _cache;
        // Tracks keys so RemoveByPrefix can clear a group of keys.
        private readonly HashSet<string> _keys = new();
        private readonly object _lock = new();

        // On a cache miss only one caller loads the value; the others wait for it.
        private readonly Dictionary<string, Task> _inflight = new();

        public CacheService(IMemoryCache cache) => _cache = cache;

        public CacheStats GetStats()
        {
            var hits = Interlocked.Read(ref _hits);
            var misses = Interlocked.Read(ref _misses);
            var total = hits + misses;
            return new CacheStats(hits, misses, total == 0 ? 0 : Math.Round((double)hits / total, 4));
        }

        public async Task<T> GetOrCreateAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory)
        {
            if (_cache.TryGetValue(key, out T? cached) && cached != null)
            {
                Interlocked.Increment(ref _hits);
                HitCounter.Add(1);
                return cached;
            }

            Interlocked.Increment(ref _misses);
            MissCounter.Add(1);

            Task<T> populate;
            lock (_lock)
            {
                if (_inflight.TryGetValue(key, out var existing))
                {
                    populate = (Task<T>)existing;
                }
                else
                {
                    populate = PopulateAsync(key, ttl, factory);
                    _inflight[key] = populate;
                }
            }

            try { return await populate; }
            finally
            {
                lock (_lock) { _inflight.Remove(key); }
            }
        }

        private async Task<T> PopulateAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory)
        {
            var value = await factory();
            _cache.Set(key, value, ttl);
            lock (_lock) { _keys.Add(key); }
            return value;
        }

        public void Remove(string key)
        {
            _cache.Remove(key);
            lock (_lock) { _keys.Remove(key); }
        }

        public void RemoveByPrefix(string prefix)
        {
            List<string> toRemove;
            lock (_lock) { toRemove = _keys.Where(k => k.StartsWith(prefix)).ToList(); }
            foreach (var k in toRemove) Remove(k);
        }
    }
}
