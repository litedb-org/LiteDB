using System;

namespace LiteDB.Client.Direct
{
    // The static host registry roots the host's settings, and a ReadTransform may capture
    // its facade or the public database. The host therefore holds the callback weakly and
    // each facade roots its own. The wrapper itself stays strongly held, so a host whose
    // callback was collected still reads as configured: an expired callback never matches
    // a request without one, nor any other delegate.
    internal sealed class DirectReadTransform
    {
        private readonly WeakReference<Func<string, BsonValue, BsonValue>> _callback;

        private DirectReadTransform(Func<string, BsonValue, BsonValue> callback) =>
            _callback = new WeakReference<Func<string, BsonValue, BsonValue>>(callback);

        internal static Func<string, BsonValue, BsonValue> Wrap(Func<string, BsonValue, BsonValue> callback) =>
            callback == null ? null : new DirectReadTransform(callback).Invoke;

        /// <summary>
        /// True when a facade requesting <paramref name="requested"/> may share a host configured
        /// with <paramref name="host"/> (a <see cref="Wrap"/> result, or an unwrapped delegate).
        /// </summary>
        internal static bool Matches(Func<string, BsonValue, BsonValue> host, Func<string, BsonValue, BsonValue> requested)
        {
            if (host?.Target is DirectReadTransform weak)
                return requested != null && weak._callback.TryGetTarget(out var original) && ReferenceEquals(original, requested);
            return ReferenceEquals(host, requested);
        }

        private BsonValue Invoke(string collection, BsonValue value) =>
            (_callback.TryGetTarget(out var callback) ? callback : throw new ObjectDisposedException(nameof(LiteDatabase)))(collection, value);
    }
}
