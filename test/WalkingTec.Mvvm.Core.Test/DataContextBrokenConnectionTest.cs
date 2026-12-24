using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace WalkingTec.Mvvm.Core.Test
{
    /// <summary><c>RunSQL</c> on a context whose connection is in the <see cref="ConnectionState.Broken"/> state.</summary>
    [TestClass]
    public class DataContextBrokenConnectionTest
    {
        /// <summary>A SQLite connection that reports Broken until it is closed, and refuses to open before that.</summary>
        private sealed class BrokenConnection : DbConnection
        {
            private readonly SqliteConnection inner = new SqliteConnection("Data Source=:memory:");
            private bool broken = true;

            public override ConnectionState State => broken ? ConnectionState.Broken : inner.State;
            [AllowNull]
            public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value; }
            public override string Database => inner.Database;
            public override string DataSource => inner.DataSource;
            public override string ServerVersion => inner.ServerVersion;
            public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

            public override void Open()
            {
                Assert.IsFalse(broken, "a broken connection was opened without being closed");
                inner.Open();
            }

            public override void Close()
            {
                broken = false;
                inner.Close();
            }

            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);
            protected override DbCommand CreateDbCommand() => inner.CreateCommand();

            protected override void Dispose(bool disposing)
            {
                inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private sealed class ContextOverConnection : DataContext
        {
            private readonly DbConnection connection;

            public ContextOverConnection(DbConnection connection) : base("unused", DBTypeEnum.SQLite)
            {
                this.connection = connection;
            }

            protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.UseSqlite(connection);
        }

        [TestMethod]
        public void RunSql_ClosesABrokenConnectionBeforeOpeningIt()
        {
            using var connection = new BrokenConnection();
            using var context = new ContextOverConnection(connection);

            var table = context.RunSQL("select 1");

            Assert.AreEqual(1, table.Rows.Count);
            Assert.AreEqual(ConnectionState.Closed, connection.State);
        }
    }
}
