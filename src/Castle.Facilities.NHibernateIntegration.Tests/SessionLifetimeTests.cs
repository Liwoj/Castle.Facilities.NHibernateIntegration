namespace Castle.Facilities.NHibernateIntegration.Tests
{
    using Castle.MicroKernel.Registration;
    using Castle.Services.Transaction;
    using NHibernate;
    using NUnit.Framework;

    [TestFixture]
    public class SessionLifetimeTests : AbstractNHibernateTestCase
    {
        protected override string ConfigurationFile => "Internal/TwoDatabaseConfiguration.xml";

        [Test]
        public async Task StatelessSessionFirstOpenedInAsyncChildBelongsToRoot()
        {
            Container.Register(Component.For<TransactionalWriter>());
            var writer = Container.Resolve<TransactionalWriter>();
            var sessions = Container.Resolve<ISessionManager>();
            NHibernate.ITransaction? first = null;
            await writer.RunAsync(async () =>
            {
                await writer.RunAsync(async () =>
                {
                    await Task.Yield();
                    using var child = sessions.OpenStatelessSession();
                    first = child.GetCurrentTransaction();
                });

                using var parent = sessions.OpenStatelessSession();
                Assert.That(first, Is.Not.Null);
                Assert.That(parent.GetCurrentTransaction(), Is.SameAs(first));
            });
            Assert.That(first!.IsActive, Is.False);
        }

        [Test]
        public async Task IndependentCallsAfterStatelessSessionClosedDoNotShareBindings()
        {
            Container.Register(Component.For<TransactionalWriter>());
            var writer = Container.Resolve<TransactionalWriter>();
            var sessions = Container.Resolve<ISessionManager>();
            sessions.OpenStatelessSession().Dispose();
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NHibernate.ITransaction? first = null;
            var pending = writer.RunAsync(async () =>
            {
                using var session = sessions.OpenStatelessSession();
                first = session.GetCurrentTransaction();
                await gate.Task;
            });
            try
            {
                await writer.RunAsync(() =>
                {
                    using var other = sessions.OpenStatelessSession();
                    Assert.That(first, Is.Not.Null);
                    Assert.That(other.GetCurrentTransaction(), Is.Not.SameAs(first));
                    return Task.CompletedTask;
                });
            }
            finally
            {
                gate.SetResult(true);
                await pending;
            }
        }

        [Test]
        public async Task FirstResolutionInsideRequiredChildPreservesBothAliases()
        {
            Container.Register(Component.For<TransactionalWriter>());
            var writer = Container.Resolve<TransactionalWriter>();
            NHibernate.ITransaction? first = null;
            NHibernate.ITransaction? second = null;

            await writer.RunAsync(async () =>
            {
                await writer.RunAsync(async () =>
                {
                    await Task.Yield();
                    var manager = Container.Resolve<ISessionManager>();
                    using var one = manager.OpenSession();
                    using var two = manager.OpenSession("db2");
                    first = one.GetCurrentTransaction();
                    second = two.GetCurrentTransaction();
                });

                var sessions = Container.Resolve<ISessionManager>();
                using var anotherTwo = sessions.OpenSession("db2");
                using var anotherOne = sessions.OpenSession();
                Assert.That(first, Is.Not.Null);
                Assert.That(second, Is.Not.Null.And.Not.SameAs(first));
                Assert.That(anotherOne.GetCurrentTransaction(), Is.SameAs(first));
                Assert.That(anotherTwo.GetCurrentTransaction(), Is.SameAs(second));
            });

            Assert.That(first!.IsActive, Is.False);
            Assert.That(second!.IsActive, Is.False);
        }

        [Test]
        public async Task UsesTransactionManagerSelectedByHostAfterFacilityRegistration([Values] bool resolveStoreFirst)
        {
            if (resolveStoreFirst) Container.Resolve<ISessionStore>();
            var host = new DefaultTransactionManager();
            Container.Register(Component.For<ITransactionManager>().Instance(host).IsDefault());
            Container.Register(Component.For<TransactionalWriter>());
            var writer = Container.Resolve<TransactionalWriter>();
            var sessions = Container.Resolve<ISessionManager>();
            var blog = new Blog { Name = "host" };

            async Task Save()
            {
                await Task.Yield();
                using var session = sessions.OpenSession();
                session.Save(blog);
            }

            await writer.RunAsync(async () =>
            {
                Assert.That(host.CurrentTransaction, Is.Not.Null);
                await Save();
                using var session = sessions.OpenSession();
                Assert.That(session.Contains(blog), Is.True);
            });
        }

        [Test]
        public async Task RequiredChildBorrowsRequestAndOwnsOnlyTheSecondAlias()
        {
            Container.Register(Component.For<TransactionalWriter>());
            var writer = Container.Resolve<TransactionalWriter>();
            var sessions = Container.Resolve<ISessionManager>();
            var manager = Container.Resolve<ITransactionManager>();
            using var request = sessions.OpenSession();
            NHibernate.ITransaction? borrowed = null;
            ISession? owned = null;
            var root = manager.CreateTransaction(System.Transactions.TransactionScopeOption.Required,
                                                 System.Transactions.IsolationLevel.ReadCommitted)!;
            try
            {
                root.Begin();
                await writer.RunAsync(async () =>
                {
                    await Task.Yield();
                    using var one = sessions.OpenSession();
                    using var two = sessions.OpenSession("db2");
                    borrowed = one.GetCurrentTransaction();
                    owned = two;
                });

                Assert.That(borrowed, Is.Not.Null);
                Assert.That(request.GetCurrentTransaction(), Is.SameAs(borrowed));
                Assert.That(owned!.IsOpen, Is.True);
                using var second = sessions.OpenSession("db2");
                Assert.That(second.GetCurrentTransaction(), Is.SameAs(owned.GetCurrentTransaction()));

                root.Rollback();
                // Observe rollback before Dispose can implicitly abort a live DB transaction.
                Assert.That(borrowed!.WasRolledBack, Is.True);
                Assert.That(owned.IsOpen, Is.False);
                Assert.That(request.IsOpen, Is.True);
            }
            finally
            {
                manager.Dispose(root);
            }
        }

        [Test]
        public async Task IndependentRequiredSessionsAfterCompletedUsing()
        {
            Container.Register(Component.For<AsyncSessionTests.Repository>());
            var repository = Container.Resolve<AsyncSessionTests.Repository>();
            var sessions = Container.Resolve<ISessionManager>();
            using (sessions.OpenSession()) { }
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = repository.Run(async () =>
            {
                using var first = sessions.OpenSession();
                // Flush mode is session-local. A change to B must not affect A.
                first.FlushMode = FlushMode.Manual;
                await release.Task;
                Assert.That(first.IsOpen, Is.True);
                Assert.That(first.FlushMode, Is.EqualTo(FlushMode.Manual));
            });
            try
            {
                await repository.Run(async () =>
                {
                    using var second = sessions.OpenSession();
                    await Task.Yield();
                    second.FlushMode = FlushMode.Commit;
                    Assert.That(second.IsOpen, Is.True);
                });
            }
            finally
            {
                release.SetResult(true);
                await a;
            }
        }

        [Test]
        public async Task CapturedContextCannotReuseSessionAfterOwnerClosesIt()
        {
            var sessions = Container.Resolve<ISessionManager>();
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task worker;
            using (var outer = sessions.OpenSession())
            {
                worker = Task.Run(async () =>
                {
                    await gate.Task;
                    using var own = sessions.OpenSession();
                    Assert.That(own.IsOpen, Is.True);
                    Assert.That(own.CreateSQLQuery("select 1").UniqueResult(), Is.EqualTo(1));
                });
            }

            gate.SetResult(true);
            await worker;
        }
    }
}
