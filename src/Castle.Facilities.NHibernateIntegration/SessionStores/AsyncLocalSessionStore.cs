#region License
// Copyright 2004-2024 Castle Project - https://www.castleproject.org/
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
#endregion

namespace Castle.Facilities.NHibernateIntegration.SessionStores
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using Castle.Services.Transaction;

    /// <summary>
    /// An implementation of <see cref="ISessionStore" />
    /// which relies on <see cref="AsyncLocal{T}" />.
    /// </summary>
    public class AsyncLocalSessionStore : AbstractDictionaryStackSessionStore
    {
        private readonly AsyncLocal<IDictionary<string, Stack<SessionDelegate>>> _sessionAsyncLocal = new();
        private readonly AsyncLocal<IDictionary<string, Stack<StatelessSessionDelegate>>> _statelessSessionAsyncLocal = new();

        // Use the same live owner lookup as DefaultSessionManager. The host can
        // select another transaction manager after the store has been resolved.
        internal Func<ITransaction?>? CurrentOwner { private get; set; }

        // A helper that opens the first session after an await must publish it to
        // the transaction owner. Its own AsyncLocal writes cannot flow back up.
        // Keep stateful and stateless maps separate even for the same alias.
        private IDictionary<string, Stack<T>> Read<T>(string key, AsyncLocal<IDictionary<string, Stack<T>>> local)
        {
            var owner = CurrentOwner?.Invoke();
            if (owner != null && owner.Context.TryGetValue(key, out var map))
                return (IDictionary<string, Stack<T>>) map;

            return local.Value!;
        }

        private void Publish<T>(string key, AsyncLocal<IDictionary<string, Stack<T>>> local,
                                IDictionary<string, Stack<T>> map)
        {
            var owner = CurrentOwner?.Invoke();
            if (owner != null) owner.Context[key] = map;
            else local.Value = map;
        }

        // Maps are never updated in place. Resolve the owner outside the lock
        // used by stores with mutable dictionaries.
        private static Stack<T>? Find<T>(string? alias, IDictionary<string, Stack<T>>? current)
        {
            if (alias == null) throw new ArgumentNullException(nameof(alias));
            return current != null && current.TryGetValue(alias, out var stack) ? stack : null;
        }

        // The default manager only stores a new binding when the alias is free.
        // Keep live borrowed bindings so that closing the original handle also
        // invalidates captured contexts. Never reuse an empty stack from a parent.
        // An open session must not be used concurrently with its owner.
        private static Stack<T> Bind<T>(string? alias, IDictionary<string, Stack<T>>? current,
                                        Action<IDictionary<string, Stack<T>>> publish)
        {
            if (alias == null) throw new ArgumentNullException(nameof(alias));

            var next = new Dictionary<string, Stack<T>>();
            if (current != null)
            {
                foreach (var item in current)
                    if (item.Value.Count != 0) next.Add(item.Key, item.Value);
            }

            if (!next.TryGetValue(alias, out var stack))
                next.Add(alias, stack = new Stack<T>());

            publish(next);
            return stack;
        }

        private protected override Stack<SessionDelegate>? FindSessionStack(string? alias) =>
            Find(alias, GetSessionDictionary());

        protected override Stack<SessionDelegate> GetSessionStackFor(string? alias) =>
            Bind(alias, GetSessionDictionary(), StoreSessionDictionary);

        protected override IDictionary<string, Stack<SessionDelegate>> GetSessionDictionary() =>
            Read(SessionSlotKey, _sessionAsyncLocal);

        protected override void StoreSessionDictionary(IDictionary<string, Stack<SessionDelegate>> dictionary) =>
            Publish(SessionSlotKey, _sessionAsyncLocal, dictionary);

        private protected override Stack<StatelessSessionDelegate>? FindStatelessSessionStack(string? alias) =>
            Find(alias, GetStatelessSessionDictionary());

        protected override Stack<StatelessSessionDelegate> GetStatelessSessionStackFor(string? alias) =>
            Bind(alias, GetStatelessSessionDictionary(), StoreStatelessSessionDictionary);

        protected override IDictionary<string, Stack<StatelessSessionDelegate>> GetStatelessSessionDictionary() =>
            Read(StatelessSessionSlotKey, _statelessSessionAsyncLocal);

        protected override void StoreStatelessSessionDictionary(IDictionary<string, Stack<StatelessSessionDelegate>> dictionary) =>
            Publish(StatelessSessionSlotKey, _statelessSessionAsyncLocal, dictionary);
    }
}
