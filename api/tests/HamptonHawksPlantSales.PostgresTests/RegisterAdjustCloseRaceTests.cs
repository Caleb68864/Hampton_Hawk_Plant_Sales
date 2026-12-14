using FluentAssertions;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.PostgresTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace HamptonHawksPlantSales.PostgresTests;

[Collection(PostgresCollection.Name)]
public sealed class RegisterAdjustCloseRaceTests
{
    private readonly PostgresFixture _pg;
    private readonly ITestOutputHelper _output;

    public RegisterAdjustCloseRaceTests(PostgresFixture pg, ITestOutputHelper output)
    {
        _pg = pg;
        _output = output;
    }

    [PostgresFact]
    public async Task Adjust_staged_against_close_cannot_change_the_sale_after_close()
    {
        var db = await _pg.CreateDatabaseAsync();
        var sale = await SaleData.PlantWithOrdersAsync(db, onHand: 5);
        Guid draft;
        Guid lineId;
        await using (var setup = db.NewStation("setup"))
        {
            draft = (await setup.Register.CreateDraftAsync(new CreateDraftRequest { WorkstationName = "POS1" })).Id;
            var scanned = await setup.Register.ScanIntoDraftAsync(draft,
                new ScanIntoDraftRequest { PlantBarcode = sale.Barcode, ScanId = "initial-scan" });
            lineId = scanned.Lines.Single().Id;
        }

        var failures = new FailureLog();
        var gate = PauseBeforeCommand.BeforeInventoryWrite();
        await using var adjuster = db.NewStation("adjust", gate, failures);
        await using var cashier = db.NewStation("close", failures: failures);

        var result = await Interleave.RunAsync(db, gate,
            () => adjuster.Register.AdjustLineAsync(draft, lineId,
                new AdjustLineRequest { PlantCatalogId = sale.PlantId, NewQty = 2 }),
            () => cashier.Register.CloseDraftAsync(draft,
                new CloseDraftRequest { PaymentMethod = "Cash", AmountTendered = 100m }));

        _output.WriteLine($"adjust: {result.First}");
        _output.WriteLine($"close: {result.Second}");
        _output.WriteLine($"close queued on a lock: {result.SecondWaitedOnLock}");
        _output.WriteLine($"Postgres errors (including retried ones): {failures}");

        result.First.Succeeded.Should().BeTrue($"adjust: {result.First}");
        result.Second.Succeeded.Should().BeTrue($"close: {result.Second}");
        result.Second.Value!.Status.Should().Be(OrderStatus.Complete);
        var final = await db.QueryAsync(ctx => ctx.OrderLines.AsNoTracking()
            .Where(l => l.OrderId == draft && l.DeletedAt == null).SumAsync(l => l.QtyFulfilled));
        final.Should().Be(result.Second.Value.Lines.Sum(l => l.QtyFulfilled),
            "the complete sale must retain the quantity included when Close returned");
        final.Should().Be(2);
    }
}
