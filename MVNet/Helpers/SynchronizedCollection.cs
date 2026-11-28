using System.Collections;

namespace MVNet
{
    /// <summary>
    /// A thin thread-safe view over an existing collection. It is used for
    /// <see cref="FetchClient.RawRequests"/>, which a shared <see cref="FetchClient"/> fills from several
    /// concurrent requests while keeping its public <see cref="List{T}"/> type.
    /// </summary>
    internal sealed class SynchronizedCollection<T> : ICollection<T>
    {
        private readonly ICollection<T> inner;
        private readonly object sync;

        public SynchronizedCollection(ICollection<T> inner)
        {
            ArgumentNullException.ThrowIfNull(inner);
            this.inner = inner;
            sync = inner;
        }

        public int Count
        {
            get
            {
                lock (sync)
                {
                    return inner.Count;
                }
            }
        }

        public bool IsReadOnly => inner.IsReadOnly;

        public void Add(T item)
        {
            lock (sync)
            {
                inner.Add(item);
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                inner.Clear();
            }
        }

        public bool Contains(T item)
        {
            lock (sync)
            {
                return inner.Contains(item);
            }
        }

        public void CopyTo(T[] array, int arrayIndex)
        {
            lock (sync)
            {
                inner.CopyTo(array, arrayIndex);
            }
        }

        public bool Remove(T item)
        {
            lock (sync)
            {
                return inner.Remove(item);
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            T[] snapshot;
            lock (sync)
            {
                snapshot = inner.ToArray();
            }

            return ((IEnumerable<T>)snapshot).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
