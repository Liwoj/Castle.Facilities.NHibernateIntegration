namespace Castle.Facilities.NHibernateIntegration.Tests
{
    using System.Configuration;
    using System.Data.SqlClient;
    using Castle.MicroKernel.Registration;
    using Castle.Services.Transaction;
    using NHibernate;
    using NUnit.Framework;

    [Transactional]
    public class TransactionalWriter
    {
        [Transaction]
        public virtual Task RunAsync(Func<Task> body) => body();

        [Transaction]
        public virtual void Run(Action body) => body();
    }

    public abstract class TransactionSessionFixture : AbstractNHibernateTestCase
    {
        protected TransactionalWriter Writer = null!;
        protected ISessionManager Sessions = null!;

        protected override void OnSetUp()
        {
            Container.Register(Component.For<TransactionalWriter>());
            Writer = Container.Resolve<TransactionalWriter>();
            Sessions = Container.Resolve<ISessionManager>();
        }

        // Read after both transaction and session cleanup, through an independent connection.
        protected static List<string> CommittedNames()
        {
            using var connection = new SqlConnection(ConfigurationManager.AppSettings["nhf.connection.connection_string.1"]);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "select NAME from BLOGTABLE2 order by BLOG_ID";
            command.CommandTimeout = 10;
            using var reader = command.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            return names;
        }
    }

    [TestFixture]
    public class TransactionSessionTests : TransactionSessionFixture
    {
        [Test]
        public async Task FirstUseInAsyncHelperSharesTheOuterUnitOfWork(
            [Values] bool lookupFirst, [Values] bool nestedRequired, [Values] bool rollback)
        {
            if (lookupFirst)
                Assert.That(Container.Resolve<ISessionStore>().FindCompatibleSession(Constants.DefaultAlias), Is.Null);

            var first = new Blog { Name = "first" };
            NHibernate.ITransaction? databaseTransaction = null;
            ISession? opened = null;
            async Task InsertFirst()
            {
                await Task.Yield();
                using var session = Sessions.OpenSession();
                opened = session;
                databaseTransaction = session.GetCurrentTransaction();
                session.Save(first);
            }

            await Writer.RunAsync(async () =>
            {
                if (nestedRequired) await Writer.RunAsync(InsertFirst);
                else await InsertFirst();

                // The helper has disposed its handle. Its entity must still be attached.
                using var session = Sessions.OpenSession();
                Assert.That(session.Contains(first), Is.True);
                Assert.That(databaseTransaction, Is.Not.Null);
                Assert.That(session.GetCurrentTransaction(), Is.SameAs(databaseTransaction));
                session.Save(new Blog { Name = "second" });
                if (rollback) Container.Resolve<ITransactionManager>().CurrentTransaction!.SetRollbackOnly();
            });

            Assert.That(opened!.IsOpen, Is.False);
            Assert.That(CommittedNames(), Is.EqualTo(rollback ? Array.Empty<string>() : new[] { "first", "second" }));
        }

        [Test]
        public async Task FailedFinalFlushCannotCommitAnEarlierHelpersWrite([Values] bool lookupFirst)
        {
            if (lookupFirst)
                Assert.That(Container.Resolve<ISessionStore>().FindCompatibleSession("unrelated"), Is.Null);

            async Task InsertFirst()
            {
                await Task.Yield();
                using var session = Sessions.OpenSession();
                session.Save(new Blog { Name = "first" });
                session.Flush();
            }

            try
            {
                await Writer.RunAsync(async () =>
                {
                    await InsertFirst();
                    using var session = Sessions.OpenSession();
                    var second = new Blog { Name = "second" };
                    session.Save(second);
                    second.Name = null!; // Violate the mapping only when the transaction flushes.
                });
                Assert.Fail("Expected the final flush to fail.");
            }
            catch (CommitResourceException error)
            {
                Assert.That(error.GetBaseException(), Is.InstanceOf<PropertyValueException>());
            }

            Assert.That(CommittedNames(), Is.Empty);
        }
    }

    [TestFixture]
    public class WorkerSessionTests : TransactionSessionFixture
    {
        public enum ParentActivity { None, Lookup, OtherAliasLookup, CompletedTransaction }

        [Test]
        public async Task RollingBackOneWorkerPreservesTheOtherWorkersCommit([Values] ParentActivity parent)
        {
            if (parent == ParentActivity.CompletedTransaction)
            {
                Writer.Run(() =>
                {
                    using var session = Sessions.OpenSession();
                    session.CreateSQLQuery("select 1").UniqueResult();
                });
            }
            else if (parent == ParentActivity.Lookup || parent == ParentActivity.OtherAliasLookup)
            {
                var alias = parent == ParentActivity.Lookup ? Constants.DefaultAlias : "unrelated";
                Assert.That(Container.Resolve<ISessionStore>().FindCompatibleSession(alias), Is.Null);
            }

            // Both workers inherit only the parent's context. Keep A's transaction open while B commits.
            using var inserted = new ManualResetEventSlim();
            using var finished = new ManualResetEventSlim();
            var timeout = TimeSpan.FromSeconds(30);
            var manager = Container.Resolve<ITransactionManager>();
            var a = Task.Run(() => Writer.Run(() =>
            {
                using var session = Sessions.OpenSession();
                session.Save(new Blog { Name = "A" });
                session.Flush();
                inserted.Set();
                if (!finished.Wait(timeout)) throw new TimeoutException("Worker B did not finish.");
                manager.CurrentTransaction!.SetRollbackOnly();
            }));
            var b = Task.Run(() =>
            {
                try
                {
                    if (!inserted.Wait(timeout)) throw new TimeoutException("Worker A did not flush.");
                    Writer.Run(() =>
                    {
                        using var session = Sessions.OpenSession();
                        session.Save(new Blog { Name = "B" });
                    });
                }
                finally
                {
                    finished.Set();
                }
            });

            await Task.WhenAll(a, b);
            Assert.That(CommittedNames(), Is.EqualTo(new[] { "B" }));
        }
    }

#if NETFRAMEWORK
    [TestFixture]
    public class CallContextWorkerSessionTests : WorkerSessionTests
    {
        protected override string ConfigurationFile => "Internal/CallContextSessionStoreConfiguration.xml";

        protected override void ConfigureContainer()
        {
            var manager = new DefaultTransactionManager(new CallContextActivityManager());
            Container.Register(Component.For<ITransactionManager>().Instance(manager).IsDefault());
        }
    }
#endif
}
