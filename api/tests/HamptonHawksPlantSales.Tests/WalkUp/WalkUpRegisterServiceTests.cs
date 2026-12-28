using FluentAssertions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.WalkUp;

public class WalkUpRegisterServiceTests
{
    private static AppDbContext CreateDb() => MockDbContextFactory.Create();

    private static (WalkUpRegisterService Service,
                    Mock<IInventoryProtectionService> ProtectionMock,
                    Mock<IAdminService> AdminMock)
        CreateService(AppDbContext db, bool defaultAllowed = true)
    {
        var protectionMock = new Mock<IInventoryProtectionService>();
        protectionMock
            .Setup(p => p.ValidateWalkupLineAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>()))
            .ReturnsAsync((Guid plantId, int qty, Guid? excludeId) =>
                defaultAllowed
                    ? (true, 999, (string?)null)
                    : (false, 0, (string?)"Walk-up availability exceeded."));

        var adminMock = new Mock<IAdminService>();
        adminMock.Setup(a => a.LogActionAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new AdminAction { Id = Guid.NewGuid() });

        var service = new WalkUpRegisterService(db, protectionMock.Object, adminMock.Object, TestConfig());
        return (service, protectionMock, adminMock);
    }

    private static IConfiguration TestConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["AdminPin"] = "1234" })
        .Build();

    [Fact]
    public async Task CreateDraft_WhenSaleClosed_IsRefused_AndCreatesNothing()
    {
        using var db = CreateDb();
        var (service, _, admin) = CreateService(db);
        admin.Setup(a => a.IsSaleClosedAsync()).ReturnsAsync(true);

        var act = () => service.CreateDraftAsync(new CreateDraftRequest { WorkstationName = "Pickup-1" });

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*closed*");
        (await db.Orders.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreateDraft_ReturnsDraftStatusWalkUpNullCustomer()
    {
        using var db = CreateDb();
        var (service, _, _) = CreateService(db);

        var result = await service.CreateDraftAsync(new CreateDraftRequest { WorkstationName = "Pickup-1" });

        result.Status.Should().Be(OrderStatus.Draft);
        result.IsWalkUp.Should().BeTrue();
        result.CustomerId.Should().BeNull();
        result.OrderNumber.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CreateDraft_AfterCancel_DoesNotReuseCancelledOrderNumber()
    {
        using var db = CreateDb();
        var (service, _, _) = CreateService(db);

        var first = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.CancelDraftAsync(first.Id, "Customer left");
        var second = await service.CreateDraftAsync(new CreateDraftRequest());

        // Cancelled drafts are soft-deleted and drop out of the filtered count, but the
        // unique index on OrderNumber still sees them.
        second.OrderNumber.Should().NotBe(first.OrderNumber);
    }

    [Fact]
    public async Task Scan_NewLine_DecrementsInventoryAndCreatesLine()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-WR-1", sku: "WR-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        var result = await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-WR-1", ScanId = "scan-1" });

        result.Lines.Should().HaveCount(1);
        result.Lines[0].QtyFulfilled.Should().Be(1);

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(4);
    }

    [Fact]
    public async Task Scan_IdempotencyKey_DeduplicatesScans()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-IDEM", sku: "IDEM-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        // First scan
        await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-IDEM", ScanId = "abc" });
        // Second scan with the same scanId should be a no-op
        var result = await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-IDEM", ScanId = "abc" });

        result.Lines.Should().HaveCount(1);
        result.Lines[0].QtyFulfilled.Should().Be(1);

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(4); // only one decrement
    }

    [Fact]
    public async Task Scan_DistinctScanIds_IncrementLine()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-MULT", sku: "MULT-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 10);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-MULT", ScanId = "s1" });
        var result = await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-MULT", ScanId = "s2" });

        result.Lines.Should().HaveCount(1);
        result.Lines[0].QtyFulfilled.Should().Be(2);
        result.Lines[0].QtyOrdered.Should().Be(2);

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(8);
    }

    [Fact]
    public async Task Scan_WalkUpLimitExceeded_ThrowsValidation()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-LIMIT", sku: "LIMIT-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 1);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, protectionMock, _) = CreateService(db);
        protectionMock
            .Setup(p => p.ValidateWalkupLineAsync(plant.Id, It.IsAny<int>(), It.IsAny<Guid?>()))
            .ReturnsAsync((false, 0, "Walk-up availability is 0."));

        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        var act = () => service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-LIMIT", ScanId = "s1" });
        await act.Should().ThrowAsync<ValidationException>();

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(1); // unchanged
    }

    [Fact]
    public async Task Scan_DelayedRetryOfAnOlderScanId_IsAReplay()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-OLD", sku: "OLD-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 10);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();
        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-OLD", ScanId = "a" });
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-OLD", ScanId = "b" });
        // The LAN delivers a late retry of "a" after "b" was applied.
        var result = await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-OLD", ScanId = "a" });

        result.Lines.Single().QtyFulfilled.Should().Be(2);
        (await db.Inventories.FindAsync(inv.Id))!.OnHandQty.Should().Be(8);
    }

    [Fact]
    public async Task Scan_RetryAfterTheLineWasVoided_IsAReplay()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-VOID", sku: "VOID-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 10);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();
        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        var scanned = await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-VOID", ScanId = "a" });
        await service.VoidLineAsync(draft.Id, scanned.Lines.Single().Id, "customer changed mind");
        var result = await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-VOID", ScanId = "a" });

        result.Lines.Should().BeEmpty();
        (await db.Inventories.FindAsync(inv.Id))!.OnHandQty.Should().Be(10);
    }

    [Fact]
    public async Task Scan_SameScanIdOnAnotherDraft_IsNotAReplay()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-TWO", sku: "TWO-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 10);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();
        var (service, _, _) = CreateService(db);
        var first = await service.CreateDraftAsync(new CreateDraftRequest());
        var second = await service.CreateDraftAsync(new CreateDraftRequest());

        await service.ScanIntoDraftAsync(first.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-TWO", ScanId = "a" });
        var result = await service.ScanIntoDraftAsync(second.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-TWO", ScanId = "a" });

        result.Lines.Single().QtyFulfilled.Should().Be(1);
        (await db.Inventories.FindAsync(inv.Id))!.OnHandQty.Should().Be(8);
    }

    private static async Task<(WalkUpRegisterService Service, Mock<IAdminService> AdminMock, Guid DraftId, Guid InventoryId)>
        SeedRefusedScan(AppDbContext db, int onHand)
    {
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-SOVR", sku: "SOVR-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: onHand);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, adminMock) = CreateService(db, defaultAllowed: false);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        return (service, adminMock, draft.Id, inv.Id);
    }

    [Fact]
    public async Task Scan_CorrectPinAndReason_OverridesAvailability_AndLogs()
    {
        using var db = CreateDb();
        var (service, adminMock, draftId, invId) = await SeedRefusedScan(db, onHand: 5);

        var result = await service.ScanIntoDraftAsync(draftId,
            new ScanIntoDraftRequest { PlantBarcode = "BC-SOVR", ScanId = "s1", Quantity = 2 },
            adminPin: "1234", adminReason: "preorder customer is a no-show");

        result.Lines.Single().QtyFulfilled.Should().Be(2);
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(3);
        adminMock.Verify(a => a.LogActionAsync(
            "WalkUpRegisterScanOverride", "OrderLine", result.Lines.Single().Id,
            "preorder customer is a no-show", It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task Scan_ReasonWithoutPin_DoesNotOverrideAvailability()
    {
        using var db = CreateDb();
        var (service, _, draftId, invId) = await SeedRefusedScan(db, onHand: 5);

        var act = () => service.ScanIntoDraftAsync(draftId,
            new ScanIntoDraftRequest { PlantBarcode = "BC-SOVR", ScanId = "s1" },
            adminPin: null, adminReason: "just a reason");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*availability*");
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(5);
    }

    [Fact]
    public async Task Scan_WrongPin_IsRejected()
    {
        using var db = CreateDb();
        var (service, _, draftId, invId) = await SeedRefusedScan(db, onHand: 5);

        var act = () => service.ScanIntoDraftAsync(draftId,
            new ScanIntoDraftRequest { PlantBarcode = "BC-SOVR", ScanId = "s1" },
            adminPin: "0000", adminReason: "reason");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("Invalid admin PIN.");
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(5);
    }

    [Fact]
    public async Task Scan_Override_CannotDriveOnHandNegative()
    {
        using var db = CreateDb();
        var (service, _, draftId, invId) = await SeedRefusedScan(db, onHand: 0);

        var act = () => service.ScanIntoDraftAsync(draftId,
            new ScanIntoDraftRequest { PlantBarcode = "BC-SOVR", ScanId = "s1" },
            adminPin: "1234", adminReason: "reason");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*out of stock*");
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(0);
    }

    [Fact]
    public async Task Scan_PinWhenAvailabilityAllows_DoesNotLogOverride()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-NOOVR", sku: "NOOVR-1");
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5));
        await db.SaveChangesAsync();
        var (service, _, adminMock) = CreateService(db, defaultAllowed: true);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-NOOVR", ScanId = "s1" },
            adminPin: "1234", adminReason: "reason");

        adminMock.Verify(a => a.LogActionAsync(
            "WalkUpRegisterScanOverride", It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Scan_UnknownBarcode_ThrowsValidation()
    {
        using var db = CreateDb();
        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        var act = () => service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "NOPE", ScanId = "s1" });
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task VoidLine_RestoresInventory_SoftDeletesLine_LogsAdminAction()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-VOID", sku: "VOID-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, adminMock) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-VOID", ScanId = "s1" });
        await service.ScanIntoDraftAsync(draft.Id,
            new ScanIntoDraftRequest { PlantBarcode = "BC-VOID", ScanId = "s2" });

        var line = await db.OrderLines.FirstAsync(l => l.OrderId == draft.Id);

        var result = await service.VoidLineAsync(draft.Id, line.Id, "Customer changed mind");

        result.Lines.Should().BeEmpty();

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(5); // restored

        var voidedLine = await db.OrderLines.IgnoreQueryFilters().FirstAsync(l => l.Id == line.Id);
        voidedLine.DeletedAt.Should().NotBeNull();

        adminMock.Verify(a => a.LogActionAsync(
            "WalkUpRegisterVoidLine",
            "OrderLine",
            line.Id,
            "Customer changed mind",
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task CancelDraft_RestoresInventoryForAllLines_SoftDeletesDraft_LogsActions()
    {
        using var db = CreateDb();
        var plantA = TestDataBuilder.CreatePlant(barcode: "BC-CA-A", sku: "CA-A");
        var plantB = TestDataBuilder.CreatePlant(barcode: "BC-CA-B", sku: "CA-B");
        var invA = TestDataBuilder.CreateInventory(plantA.Id, onHandQty: 5);
        var invB = TestDataBuilder.CreateInventory(plantB.Id, onHandQty: 5);

        db.PlantCatalogs.AddRange(plantA, plantB);
        db.Inventories.AddRange(invA, invB);
        await db.SaveChangesAsync();

        var (service, _, adminMock) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-CA-A", ScanId = "s1" });
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-CA-A", ScanId = "s2" });
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-CA-B", ScanId = "s3" });

        var result = await service.CancelDraftAsync(draft.Id, "Customer left");

        var freshInvA = await db.Inventories.FindAsync(invA.Id);
        var freshInvB = await db.Inventories.FindAsync(invB.Id);
        freshInvA!.OnHandQty.Should().Be(5);
        freshInvB!.OnHandQty.Should().Be(5);

        var cancelled = await db.Orders.IgnoreQueryFilters().FirstAsync(o => o.Id == draft.Id);
        cancelled.DeletedAt.Should().NotBeNull();
        cancelled.Status.Should().Be(OrderStatus.Cancelled);

        adminMock.Verify(a => a.LogActionAsync(
            "WalkUpRegisterCancelDraft",
            "Order",
            draft.Id,
            "Customer left",
            It.IsAny<string?>()), Times.Once);

        // 2 distinct lines × 1 restore log each
        adminMock.Verify(a => a.LogActionAsync(
            "WalkUpRegisterCancelLineRestore",
            "OrderLine",
            It.IsAny<Guid>(),
            "Customer left",
            It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CloseDraft_WithLines_SetsCompleteAndPersistsPayment()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-CL", sku: "CL-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-CL", ScanId = "s1" });

        var result = await service.CloseDraftAsync(draft.Id, new CloseDraftRequest
        {
            PaymentMethod = "cash",
            AmountTendered = 20.00m
        });

        result.Status.Should().Be(OrderStatus.Complete);
        // Known methods are stored in one spelling so the payment report does not split.
        result.PaymentMethod.Should().Be("Cash");
        result.AmountTendered.Should().Be(20.00m);
    }

    private static async Task<(WalkUpRegisterService Service, Guid DraftId)> DraftWithThreeAtFourFiftyAsync(AppDbContext db)
    {
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-PAY", sku: "PAY-1");
        plant.Price = 4.50m;
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(TestDataBuilder.CreateInventory(plant.Id, onHandQty: 5));
        await db.SaveChangesAsync();
        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-PAY", ScanId = "p1", Quantity = 3 });
        return (service, draft.Id);
    }

    [Fact]
    public async Task CloseDraft_CashShortOfTheTotal_IsRefusedAndTheDraftStaysOpen()
    {
        using var db = CreateDb();
        var (service, draftId) = await DraftWithThreeAtFourFiftyAsync(db);

        var act = () => service.CloseDraftAsync(draftId, new CloseDraftRequest { PaymentMethod = "Cash", AmountTendered = 5m });

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*less than the total ($13.50)*");
        (await db.Orders.SingleAsync(o => o.Id == draftId)).Status.Should().Be(OrderStatus.Draft);
    }

    [Theory]
    [InlineData("Cash", 13.50)]
    [InlineData("Card", 0)]
    public async Task CloseDraft_ExactCashOrAnyCardAmount_Closes(string method, double tendered)
    {
        using var db = CreateDb();
        var (service, draftId) = await DraftWithThreeAtFourFiftyAsync(db);

        var result = await service.CloseDraftAsync(draftId, new CloseDraftRequest { PaymentMethod = method, AmountTendered = (decimal)tendered });

        result.Status.Should().Be(OrderStatus.Complete);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(10_000_000_000)]
    public async Task CloseDraft_NegativeOrOverflowingTender_IsA400NotAStoredValue(double tendered)
    {
        using var db = CreateDb();
        var (service, draftId) = await DraftWithThreeAtFourFiftyAsync(db);

        var act = () => service.CloseDraftAsync(draftId, new CloseDraftRequest { PaymentMethod = "Card", AmountTendered = (decimal)tendered });

        await act.Should().ThrowAsync<ValidationException>();
        (await db.Orders.SingleAsync(o => o.Id == draftId)).AmountTendered.Should().BeNull();
    }

    [Fact]
    public async Task CloseDraft_RetriedAfterItCommitted_ReturnsTheClosedSale()
    {
        using var db = CreateDb();
        var (service, draftId) = await DraftWithThreeAtFourFiftyAsync(db);
        await service.CloseDraftAsync(draftId, new CloseDraftRequest { PaymentMethod = "Cash", AmountTendered = 20m });

        var retry = await service.CloseDraftAsync(draftId, new CloseDraftRequest { PaymentMethod = "Card", AmountTendered = 0m });

        retry.Status.Should().Be(OrderStatus.Complete);
        retry.PaymentMethod.Should().Be("Cash", "the retry does not rewrite the recorded payment");
        retry.AmountTendered.Should().Be(20m);
    }

    [Fact]
    public async Task CloseDraft_NoLines_ThrowsValidation()
    {
        using var db = CreateDb();
        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());

        var act = () => service.CloseDraftAsync(draft.Id, new CloseDraftRequest());
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task GetOpenDrafts_ReturnsOnlyDraftWalkUp()
    {
        using var db = CreateDb();
        var (service, _, _) = CreateService(db);
        var d1 = await service.CreateDraftAsync(new CreateDraftRequest());
        var d2 = await service.CreateDraftAsync(new CreateDraftRequest());

        // Add a non-draft, non-walkup order — should not appear
        var customer = TestDataBuilder.CreateCustomer();
        var preorder = TestDataBuilder.CreateOrder(customer.Id, OrderStatus.Open, isWalkUp: false);
        db.Customers.Add(customer);
        db.Orders.Add(preorder);
        await db.SaveChangesAsync();

        var open = await service.GetOpenDraftsAsync(null);
        open.Select(o => o.Id).Should().Contain(new[] { d1.Id, d2.Id });
        open.Should().OnlyContain(o => o.Status == OrderStatus.Draft && o.IsWalkUp);
    }

    [Fact]
    public async Task AdjustLine_ReduceQty_RestoresInventory()
    {
        using var db = CreateDb();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-ADJ", sku: "ADJ-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: 10);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (service, _, _) = CreateService(db);
        var draft = await service.CreateDraftAsync(new CreateDraftRequest());
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-ADJ", ScanId = "s1" });
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-ADJ", ScanId = "s2" });
        await service.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-ADJ", ScanId = "s3" });

        // Inventory should be 7 now
        var line = await db.OrderLines.FirstAsync(l => l.OrderId == draft.Id);

        await service.AdjustLineAsync(draft.Id, line.Id,
            new AdjustLineRequest { PlantCatalogId = plant.Id, NewQty = 1 });

        var freshInv = await db.Inventories.FindAsync(inv.Id);
        freshInv!.OnHandQty.Should().Be(9); // 7 + 2 restored
        var freshLine = await db.OrderLines.FindAsync(line.Id);
        freshLine!.QtyFulfilled.Should().Be(1);
    }

    private static async Task<(WalkUpRegisterService Service, Guid DraftId, Guid LineId, Guid PlantId, Guid InventoryId)>
        SeedDraftWithOneScannedUnit(AppDbContext db, int onHand, bool defaultAllowed)
    {
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-OVR", sku: "OVR-1");
        var inv = TestDataBuilder.CreateInventory(plant.Id, onHandQty: onHand);
        db.PlantCatalogs.Add(plant);
        db.Inventories.Add(inv);
        await db.SaveChangesAsync();

        var (allowingService, _, _) = CreateService(db, defaultAllowed: true);
        var draft = await allowingService.CreateDraftAsync(new CreateDraftRequest());
        await allowingService.ScanIntoDraftAsync(draft.Id, new ScanIntoDraftRequest { PlantBarcode = "BC-OVR", ScanId = "s1" });
        var line = await db.OrderLines.FirstAsync(l => l.OrderId == draft.Id);

        var (service, _, _) = CreateService(db, defaultAllowed);
        return (service, draft.Id, line.Id, plant.Id, inv.Id);
    }

    [Fact]
    public async Task AdjustLine_ReasonWithoutPin_DoesNotOverrideAvailability()
    {
        using var db = CreateDb();
        var (service, draftId, lineId, plantId, invId) = await SeedDraftWithOneScannedUnit(db, onHand: 10, defaultAllowed: false);

        var act = () => service.AdjustLineAsync(draftId, lineId,
            new AdjustLineRequest { PlantCatalogId = plantId, NewQty = 3 },
            adminPin: null, adminReason: "just a reason");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*availability*");
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(9);
        (await db.OrderLines.FindAsync(lineId))!.QtyFulfilled.Should().Be(1);
    }

    [Fact]
    public async Task AdjustLine_WrongPin_IsRejected()
    {
        using var db = CreateDb();
        var (service, draftId, lineId, plantId, _) = await SeedDraftWithOneScannedUnit(db, onHand: 10, defaultAllowed: false);

        var act = () => service.AdjustLineAsync(draftId, lineId,
            new AdjustLineRequest { PlantCatalogId = plantId, NewQty = 3 },
            adminPin: "0000", adminReason: "reason");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("Invalid admin PIN.");
    }

    [Fact]
    public async Task AdjustLine_CorrectPinAndReason_OverridesAvailability()
    {
        using var db = CreateDb();
        var (service, draftId, lineId, plantId, invId) = await SeedDraftWithOneScannedUnit(db, onHand: 10, defaultAllowed: false);

        var result = await service.AdjustLineAsync(draftId, lineId,
            new AdjustLineRequest { PlantCatalogId = plantId, NewQty = 3 },
            adminPin: "1234", adminReason: "admin says so");

        result.Lines.Single().QtyFulfilled.Should().Be(3);
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(7);
    }

    [Fact]
    public async Task AdjustLine_Override_CannotDriveOnHandNegative()
    {
        using var db = CreateDb();
        // 2 on hand, 1 already scanned into the draft: only 1 unit left to take.
        var (service, draftId, lineId, plantId, invId) = await SeedDraftWithOneScannedUnit(db, onHand: 2, defaultAllowed: false);

        var act = () => service.AdjustLineAsync(draftId, lineId,
            new AdjustLineRequest { PlantCatalogId = plantId, NewQty = 5 },
            adminPin: "1234", adminReason: "admin says so");

        await act.Should().ThrowAsync<ValidationException>().WithMessage("Insufficient inventory*");
        (await db.Inventories.FindAsync(invId))!.OnHandQty.Should().Be(1);
        (await db.OrderLines.FindAsync(lineId))!.QtyFulfilled.Should().Be(1);
    }
}
