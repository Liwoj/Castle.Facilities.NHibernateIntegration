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

        // Maps published by this store are never updated in place. Resolve the
        // owner outside the lock used by stores with mutable dictionaries.
        private protected override Stack<SessionDelegate>? FindSessionStack(string? alias)
        {
            if (alias == null) throw new ArgumentNullException(nameof(alias));
            var current = GetSessionDictionary();
            return current != null && current.TryGetValue(alias, out var stack) ? stack : null;
        }

        protected override IDictionary<string, Stack<SessionDelegate>> GetSessionDictionary()
        {
            var owner = CurrentOwner?.Invoke();
            if (owner != null && owner.Context.TryGetValue(SessionSlotKey, out var sessions))
                return (IDictionary<string, Stack<SessionDelegate>>)sessions;

            return _sessionAsyncLocal.Value!;
        }

        protected override void StoreSessionDictionary(IDictionary<string, Stack<SessionDelegate>> dictionary)
        {
            var owner = CurrentOwner?.Invoke();
            if (owner != null) owner.Context[SessionSlotKey] = dictionary;
            else _sessionAsyncLocal.Value = dictionary;
        }

        // Publish a new map for each new binding. Existing stacks refer to
        // borrowed sessions and are invalidated when their owner closes them.
        protected override Stack<SessionDelegate> GetSessionStackFor(string? alias)
        {
            if (alias == null) throw new ArgumentNullException(nameof(alias));

            var current = GetSessionDictionary();
            var next = new Dictionary<string, Stack<SessionDelegate>>();
            if (current != null)
            {
                foreach (var item in current)
                    if (item.Value.Count != 0) next.Add(item.Key, item.Value);
            }

            if (!next.TryGetValue(alias, out var stack))
                next.Add(alias, stack = new Stack<SessionDelegate>());

            StoreSessionDictionary(next);
            return stack;
        }

        protected override IDictionary<string, Stack<StatelessSessionDelegate>> GetStatelessSessionDictionary()
        {
            return _statelessSessionAsyncLocal.Value!;
        }

        protected override void StoreStatelessSessionDictionary(IDictionary<string, Stack<StatelessSessionDelegate>> dictionary)
        {
            _statelessSessionAsyncLocal.Value = dictionary;
        }
    }
}
