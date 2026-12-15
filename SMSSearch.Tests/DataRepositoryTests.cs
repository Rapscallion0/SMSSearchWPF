using Microsoft.Data.SqlClient;
using Moq;
using SMS_Search.Data;
using SMS_Search.Utils;
using Xunit;

namespace SMSSearch.Tests
{
    public class DataRepositoryTests
    {
        [Fact]
        public void GetConnectionString_WindowsAuth_SetsIntegratedSecurity()
        {
            var repo = new DataRepository(new Mock<ILoggerService>().Object);

            var connStr = repo.GetConnectionString("localhost", "TestDb", null, null);
            var parsed = new SqlConnectionStringBuilder(connStr);

            Assert.Equal("localhost", parsed.DataSource);
            Assert.Equal("TestDb", parsed.InitialCatalog);
            Assert.True(parsed.IntegratedSecurity);
            Assert.False(parsed.Pooling);
            Assert.False(parsed.Encrypt);
        }

        [Fact]
        public void GetConnectionString_SqlAuthWithSpecialCharacters_EscapesSafely()
        {
            var repo = new DataRepository(new Mock<ILoggerService>().Object);
            const string trickyPassword = "p@ss;word=1\"2";

            var connStr = repo.GetConnectionString("srv\\inst", "Db;1", "sa", trickyPassword);
            var parsed = new SqlConnectionStringBuilder(connStr);

            Assert.Equal("srv\\inst", parsed.DataSource);
            Assert.Equal("Db;1", parsed.InitialCatalog);
            Assert.Equal("sa", parsed.UserID);
            Assert.Equal(trickyPassword, parsed.Password);
            Assert.False(parsed.IntegratedSecurity);
        }

        [Fact]
        public void GetQueryCommandTimeout_UsesSettingOrDefault120AndAllowsZero()
        {
            var logger = new Mock<ILoggerService>().Object;
            var repoDefault = new DataRepository(logger);
            Assert.Equal(120, repoDefault.GetQueryCommandTimeout());

            var settings = new Mock<SMS_Search.Services.ISettingsRepository>();
            settings.Setup(s => s.GetValue(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds)).Returns("0");
            var repoUnlimited = new DataRepository(logger, settings.Object);
            Assert.Equal(0, repoUnlimited.GetQueryCommandTimeout());

            settings.Setup(s => s.GetValue(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds)).Returns("240");
            Assert.Equal(240, repoUnlimited.GetQueryCommandTimeout());

            settings.Setup(s => s.GetValue(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds)).Returns("-5");
            Assert.Equal(120, repoUnlimited.GetQueryCommandTimeout());
        }

        [Fact]
        public void TryStripTrailingOrderBy_StripsOuterOrderByButPreservesSubqueriesTopAndOffset()
        {
            string heavyQuery = @"
                SELECT CLT.F1148, -- ORDER BY comment
                       ROW_NUMBER() OVER (ORDER BY CLT.F1148) AS rn,
                       'ORDER BY in literal' AS txt
                FROM CLT_TAB CLT
                JOIN (SELECT TOP 5 F1148 FROM RPT_PAY_N ORDER BY F64 DESC) sub ON sub.F1148 = CLT.F1148
                GROUP BY CLT.F1148
                ORDER BY CLT.F1148 DESC;";

            bool stripped = DataRepository.TryStripTrailingOrderBy(heavyQuery, out string withoutOrderBy);
            Assert.True(stripped);
            Assert.DoesNotContain("ORDER BY CLT.F1148 DESC", withoutOrderBy);
            Assert.Contains("ROW_NUMBER() OVER (ORDER BY CLT.F1148)", withoutOrderBy);
            Assert.Contains("JOIN (SELECT TOP 5 F1148 FROM RPT_PAY_N ORDER BY F64 DESC)", withoutOrderBy);

            string topQuery = "SELECT TOP 100 F1148 FROM CLT_TAB ORDER BY F1148 DESC";
            Assert.False(DataRepository.TryStripTrailingOrderBy(topQuery, out _));

            string offsetQuery = "SELECT F1148 FROM CLT_TAB ORDER BY F1148 OFFSET 0 ROWS FETCH NEXT 50 ROWS ONLY";
            Assert.False(DataRepository.TryStripTrailingOrderBy(offsetQuery, out _));
            Assert.True(DataRepository.HasTopLevelOffsetFetch(offsetQuery));
            Assert.False(DataRepository.HasTopLevelOffsetFetch(heavyQuery));
        }

        [Fact]
        public async System.Threading.Tasks.Task ConnectionSectionViewModel_QueryTimeoutSeconds_DefaultsTo120AllowsZeroAndRejectsNegative()
        {
            var repoMock = new Mock<SMS_Search.Services.ISettingsRepository>();
            repoMock.Setup(r => r.GetValue(AppSettings.Sections.Connection, AppSettings.Keys.WindowsAuth)).Returns("True");
            repoMock.Setup(r => r.SaveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns(System.Threading.Tasks.Task.CompletedTask);

            using var vm = new SMS_Search.ViewModels.Settings.ConnectionSectionViewModel(
                repoMock.Object,
                new Mock<IDataRepository>().Object,
                new Mock<ILoggerService>().Object,
                new Mock<SMS_Search.Services.IDialogService>().Object);

            Assert.Equal(120, vm.QueryTimeoutSeconds.Value);

            vm.QueryTimeoutSeconds.Value = 0;
            Assert.Equal(0, vm.QueryTimeoutSeconds.Value);
            await System.Threading.Tasks.Task.Delay(750);
            repoMock.Verify(r => r.SaveAsync(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds, "0"), Times.Once);

            vm.QueryTimeoutSeconds.Value = -1;
            await System.Threading.Tasks.Task.Delay(750);
            repoMock.Verify(r => r.SaveAsync(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds, "-1"), Times.Never);
        }
    }
}

