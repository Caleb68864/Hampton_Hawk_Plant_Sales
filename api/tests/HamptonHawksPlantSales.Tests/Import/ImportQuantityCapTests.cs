using System.Text;
using FluentAssertions;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace HamptonHawksPlantSales.Tests.Import;

public class ImportQuantityCapTests
{
    private static MemoryStream Csv(string text) => new(Encoding.UTF8.GetBytes(text));

    private static async Task<(ImportService svc, Infrastructure.Data.AppDbContext db, ImportResultResponse result)> Run(string qty)
    {
        var db = MockDbContextFactory.Create();
        db.PlantCatalogs.Add(TestDataBuilder.CreatePlant(sku: "SKU-1", barcode: "BC-1"));
        db.PlantCatalogs.Add(TestDataBuilder.CreatePlant(sku: "SKU-2", barcode: "BC-2"));
        await db.SaveChangesAsync();
        var svc = new ImportService(db);
        var result = await svc.ImportAsync(ImportType.Orders, "orders.csv",
            Csv($"OrderNumber,CustomerDisplayName,Sku,QtyOrdered\nO-1,Alex,SKU-1,{qty}\nO-1,Alex,SKU-2,2\n"));
        return (svc, db, result);
    }

    [Fact]
    public async Task Qty10000_Imports()
    {
        var (_, db, result) = await Run("10000");
        using var _d = db;
        result.ImportedCount.Should().Be(2);
        (await db.OrderLines.AnyAsync(l => l.QtyOrdered == 10000)).Should().BeTrue();
    }

    [Theory]
    [InlineData("10001")]
    [InlineData("50000")]
    [InlineData("99999999999")]
    [InlineData("0")]
    public async Task OverCapOrOverflowQty_IsIssue_AndOtherRowStillImports(string qty)
    {
        var (svc, db, result) = await Run(qty);
        using var _d = db;
        result.ImportedCount.Should().Be(1);
        result.SkippedCount.Should().Be(1);
        var page = await svc.GetBatchIssuesAsync(result.BatchId, null, new PaginationParams { Page = 1, PageSize = 100 });
        page.Items.Should().ContainSingle(i => i.IssueType == "InvalidQuantity" && i.RowNumber == 2);
        (await db.OrderLines.ToListAsync()).Should().ContainSingle().Which.QtyOrdered.Should().Be(2);
    }
}
