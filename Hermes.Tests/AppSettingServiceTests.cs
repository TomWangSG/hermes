using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the operator-editable settings store, and in particular the rule that a blank is
/// the same as nothing stored - which is what lets clearing the Admin field restore the
/// configured default rather than switching the behaviour off.
/// </summary>
[TestClass]
public sealed class AppSettingServiceTests
{
    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    [TestMethod]
    public async Task AKeyThatWasNeverSetReadsAsNull()
    {
        Assert.IsNull(await Service().GetAsync(AppSettingKey.EmailRedirectAllTo));
    }

    [TestMethod]
    public async Task AValueSurvivesAndComesBackTrimmed()
    {
        IAppSettingService service = Service();

        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "  tester@indium.com  ", "austin");

        Assert.AreEqual("tester@indium.com", await service.GetAsync(AppSettingKey.EmailRedirectAllTo));
    }

    [TestMethod]
    public async Task SettingItAgainReplacesRatherThanDuplicates()
    {
        IAppSettingService service = Service();

        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "first@indium.com", "austin");
        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "second@indium.com", "austin");

        Assert.AreEqual("second@indium.com", await service.GetAsync(AppSettingKey.EmailRedirectAllTo));

        await using HermesContext check = Context();
        Assert.AreEqual(1, await check.AppSettings.CountAsync(),
            "The key is the primary key; a second write must update, not insert.");
    }

    [TestMethod]
    public async Task ClearingReadsBackAsNothingSet()
    {
        // The distinction that matters: cleared means "fall back to configuration", not
        // "redirect to an empty address".
        IAppSettingService service = Service();

        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");
        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, null, "austin");

        Assert.IsNull(await service.GetAsync(AppSettingKey.EmailRedirectAllTo));
    }

    [TestMethod]
    public async Task AWhitespaceValueIsTreatedAsCleared()
    {
        IAppSettingService service = Service();

        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");
        await service.SetAsync(AppSettingKey.EmailRedirectAllTo, "   ", "austin");

        Assert.IsNull(await service.GetAsync(AppSettingKey.EmailRedirectAllTo),
            "A field someone emptied by selecting and deleting leaves whitespace as often as not.");
    }

    [TestMethod]
    public async Task ClearingSomethingNeverSetWritesNoRow()
    {
        // A row whose value is null would claim someone set this to nothing, which is not
        // what happened.
        await Service().SetAsync(AppSettingKey.EmailRedirectAllTo, null, "austin");

        await using HermesContext check = Context();
        Assert.AreEqual(0, await check.AppSettings.CountAsync());
    }

    [TestMethod]
    public async Task TheChangeRecordsWhoMadeIt()
    {
        await Service().SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "HQ\\austin");

        await using HermesContext check = Context();
        AppSetting saved = await check.AppSettings.SingleAsync();

        Assert.AreEqual("HQ\\austin", saved.ModifiedBy);
        Assert.AreNotEqual(default, saved.ModifiedOn);
    }

    [TestMethod]
    public async Task AnActorIsRequired()
    {
        // Settings are changed by people and the row says which; an empty actor would make
        // the audit trail useless at exactly the point it is needed.
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => Service().SetAsync(AppSettingKey.EmailRedirectAllTo, "a@b.com", "  "));
    }

    private IAppSettingService Service() =>
        new AppSettingService(new InMemoryFactory(database), NullLogger<AppSettingService>.Instance);

    private HermesContext Context() => new InMemoryFactory(database).CreateDbContext();

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
