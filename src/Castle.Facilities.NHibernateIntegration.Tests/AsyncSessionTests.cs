namespace Castle.Facilities.NHibernateIntegration.Tests
{
    using System.Configuration;
    using System.Data.SqlClient;
    using Castle.MicroKernel.Registration;
    using Castle.Services.Transaction;
    using NHibernate;
    using NUnit.Framework;

    [TestFixture]
    public class AsyncSessionTests : AbstractNHibernateTestCase
    {
        [NHSessionAware]
        public class Repository
        {
            [NHSessionRequired]
            public virtual Task Run(Func<Task> body) => body();

            [NHSessionRequired]
            public virtual Task<int> Get(Func<Task<int>> body) => body();
        }

        public enum Outcome { Success, Fault, Cancellation }

        [Test]
        public async Task OriginalFaultsSurviveCompletion([Values] bool generic, [Values] bool delayed)
        {
            Container.Register(Component.For<Repository>());
            var repository = Container.Resolve<Repository>();
            var store = Container.Resolve<ISessionStore>();
            ISession? session = null;
            var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var faults = new Exception[] { new OperationCanceledException(), new InvalidOperationException() };
            if (!delayed) source.SetException(faults);

            Task<int> Work()
            {
                session = store.FindCompatibleSession(Constants.DefaultAlias);
                return source.Task;
            }

            Task result = generic ? repository.Get(Work) : repository.Run(Work);
            if (delayed) source.SetException(faults);

            try
            {
                await result;
                Assert.Fail("The target faulted.");
            }
            catch (OperationCanceledException ex)
            {
                Assert.That(ex, Is.SameAs(faults[0]));
            }

            Assert.That(result.IsFaulted, Is.True);
            Assert.That(result.Exception!.InnerExceptions, Is.EqualTo(faults));
            Assert.That(session!.IsOpen, Is.False);
        }

        [Test]
        public async Task RequiredSessionLivesUntilCompletion([Values] bool generic, [Values] Outcome outcome)
        {
            Container.Register(Component.For<Repository>());
            var repository = Container.Resolve<Repository>();
            var store = Container.Resolve<ISessionStore>();
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            ISession? session = null;
            ISession? resumed = null;
            var failure = new InvalidOperationException();
            var token = new CancellationToken(true);
            async Task<int> Work()
            {
                session = store.FindCompatibleSession(Constants.DefaultAlias);
                await gate.Task.ConfigureAwait(false);
                resumed = store.FindCompatibleSession(Constants.DefaultAlias);
                if (outcome == Outcome.Fault) throw failure;
                if (outcome == Outcome.Cancellation) token.ThrowIfCancellationRequested();
                return 42;
            }

            Assert.That(store.IsCurrentActivityEmptyFor(Constants.DefaultAlias), Is.True);
            Task result = generic ? repository.Get(Work) : repository.Run(Work);
            var open = session!.IsOpen;
            var caller = store.FindCompatibleSession(Constants.DefaultAlias);
            gate.SetResult(0);
            try
            {
                await result;
                Assert.That(outcome, Is.EqualTo(Outcome.Success));
                if (generic) Assert.That(await (Task<int>) result, Is.EqualTo(42));
            }
            catch (InvalidOperationException ex) when (outcome == Outcome.Fault)
            {
                Assert.That(ex, Is.SameAs(failure));
            }
            catch (OperationCanceledException ex) when (outcome == Outcome.Cancellation)
            {
                Assert.That(result.IsCanceled, Is.True);
                Assert.That(ex.CancellationToken, Is.EqualTo(token));
            }

            Assert.That(open, Is.True);
            Assert.That(caller, Is.Null);
            Assert.That(resumed, Is.SameAs(session));
            Assert.That(session.IsOpen, Is.False);
            Assert.That(store.IsCurrentActivityEmptyFor(Constants.DefaultAlias), Is.True);
        }

        [Test]
        public async Task RequiredSessionDoesNotCloseTheCallersSession()
        {
            Container.Register(Component.For<Repository>());
            var repository = Container.Resolve<Repository>();
            var store = Container.Resolve<ISessionStore>();
            using var outer = Container.Resolve<ISessionManager>().OpenSession();
            await repository.Run(async () =>
            {
                await Task.Yield();
                Assert.That(store.FindCompatibleSession(Constants.DefaultAlias), Is.SameAs(outer));
            });
            Assert.That(outer.IsOpen, Is.True);
            Assert.That(store.FindCompatibleSession(Constants.DefaultAlias), Is.SameAs(outer));
        }

        [Transactional]
        public class Writer
        {
            [Transaction]
            public virtual Task Run(Func<Task> body) => body();

            [Transaction]
            public virtual Task<int> Get(Func<Task<int>> body) => body();

            [Transaction]
            public virtual void Insert(ISessionManager sessions)
            {
                using var session = sessions.OpenSession();
                session.Save(new Blog { Name = "after" });
            }
        }

        [Test]
        public async Task RequestSessionWritesAreAtomic([Values] bool generic, [Values] bool delayed, [Values] Outcome outcome)
        {
            Container.Register(Component.For<Writer>());
            var writer = Container.Resolve<Writer>();
            var sessions = Container.Resolve<ISessionManager>();
            var manager = Container.Resolve<ITransactionManager>();
            using var request = sessions.OpenSession();
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failure = new InvalidOperationException();
            var token = new CancellationToken(true);
            async Task<int> Work()
            {
                using var session = sessions.OpenSession();
                session.Save(new Blog { Name = "before" });
                if (delayed) await gate.Task.ConfigureAwait(false);
                writer.Insert(sessions);
                if (outcome == Outcome.Fault) throw failure;
                if (outcome == Outcome.Cancellation) token.ThrowIfCancellationRequested();
                return 42;
            }

            Task result = generic ? writer.Get(Work) : writer.Run(Work);
            int? visible = null;
            if (delayed)
            {
                try { visible = CountCommittedRows(); }
                finally { gate.SetResult(0); }
            }
            try
            {
                await result;
                Assert.That(outcome, Is.EqualTo(Outcome.Success));
                if (generic) Assert.That(await (Task<int>) result, Is.EqualTo(42));
            }
            catch (InvalidOperationException ex) when (outcome == Outcome.Fault)
            {
                Assert.That(ex, Is.SameAs(failure));
            }
            catch (OperationCanceledException ex) when (outcome == Outcome.Cancellation)
            {
                Assert.That(result.IsCanceled, Is.True);
                Assert.That(ex.CancellationToken, Is.EqualTo(token));
            }

            if (delayed) Assert.That(visible, Is.Zero);
            Assert.That(CountCommittedRows(), Is.EqualTo(outcome == Outcome.Success ? 2 : 0));
            Assert.That(manager.CurrentTransaction, Is.Null);
            Assert.That(request.IsOpen, Is.True);
        }

        private static int CountCommittedRows()
        {
            // Observe committed rows without waiting for the writer's locks.
            using var connection = new SqlConnection(ConfigurationManager.AppSettings["nhf.connection.connection_string.1"]);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "select count(*) from BLOGTABLE2 with (readpast, readcommittedlock)";
            return (int) command.ExecuteScalar()!;
        }
    }
}
