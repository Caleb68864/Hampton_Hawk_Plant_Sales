using FluentAssertions;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.PostgresTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace HamptonHawksPlantSales.PostgresTests;

/// <summary>
/// Pins existing behaviour (passes on the code before the 12-28 review): a pick-list session scan chose its candidate lines (filtering on member order
/// status) and only then locked those lines. A bulk cancel that committed between the
/// two still let the scan take stock on the cancelled order. The scan is held just
/// before it locks its lines; the cancel runs to completion in between.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class SessionScanCancelRaceTests
{
    private readonly PostgresFixture _pg;
    private readonly ITestOutputHelper _output;

    public SessionScanCancelRaceTests(PostgresFixture pg, ITestOutputHelper output)
    {
        _pg = pg;
        _output = output;
    }

    [PostgresFact]
    public async Task A_session_scan_that_loses_a_race_with_a_cancel_takes_no_stock()
    {
        var db = await _pg.CreateDatabaseAsync();
        var sale = await SaleData.PlantWithOrdersAsync(db, 5, 3);
        var orderId = sale.OrderIds[0];
        await db.ExecuteAsync(async ctx =>
        {
            var order = await ctx.Orders.SingleAsync(o => o.Id == orderId);
            order.Status = OrderStatus.InProgress; // no Open->InProgress write to collide on
            await ctx.SaveChangesAsync();
        });
        var session = new ScanSession
        {
            EntityKind = ScanSessionEntityKind.AdHoc,
            WorkstationName = "Pickup 1",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        session.Members.Add(new ScanSessionMember { OrderId = orderId });
        await db.ExecuteAsync(async ctx => { ctx.ScanSessions.Add(session); await ctx.SaveChangesAsync(); });

        var failures = new FailureLog();
        var gate = new PauseBeforeCommand("before order-line row lock",
            sql => sql.Contains("SELECT 1 FROM \"OrderLines\"", StringComparison.Ordinal)
                   && sql.Contains("FOR UPDATE", StringComparison.Ordinal));
        await using var pickup = db.NewStation("pickup", gate, failures);
        await using var desk = db.NewStation("desk", failures: failures);

        var result = await Interleave.RunAsync(db, gate,
            () => pickup.Sessions.ScanInSessionAsync(session.Id, sale.Barcode, 1, "late-scan"),
            () => desk.Orders.BulkSetStatusAsync(
                new BulkSetOrderStatusRequest { OrderIds = new() { orderId }, TargetStatus = OrderStatus.Cancelled }, "customer cancelled"));
        _output.WriteLine($"scan: {result.First}\ncancel: {result.Second}\nerrors: {failures}");

        result.Second.Succeeded.Should().BeTrue($"cancel: {result.Second}");
        result.First.Succeeded.Should().BeTrue($"the scan must finish (after its retry), not just fail: {result.First}");
        result.First.Value!.Result.Should().NotBe(ScanSessionResult.Accepted, "the only member order was cancelled");
        (await SaleData.OnHandAsync(db, sale.PlantId)).Should().Be(5, "the order was cancelled before the scan locked its lines");
        (await SaleData.TotalFulfilledAsync(db, sale.PlantId)).Should().Be(0);
    }
}
