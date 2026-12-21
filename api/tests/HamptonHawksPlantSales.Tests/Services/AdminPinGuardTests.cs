using FluentAssertions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Models;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.Services;

public class AdminPinGuardTests : IDisposable
{
    private static readonly DateTime InitialTime = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    public AdminPinGuardTests()
    {
        AdminPinGuard.ResetForTests();
        AdminPinFailures.Elapsed = () => TimeSpan.FromHours(1);
    }

    public void Dispose() => AdminPinGuard.ResetForTests();

    [Fact]
    public void Test_01_CorrectPinAndReasonReturnsTrue()
    {
        AdminPinGuard.TryOverride("1234", "Reason", "1234").Should().BeTrue();
    }

    [Fact]
    public void Test_02_BlankPinReturnsFalse()
    {
        AdminPinGuard.TryOverride(" ", "Reason", "1234").Should().BeFalse();
    }

    [Fact]
    public void Test_03_WrongPinThrowsInvalidMessage()
    {
        var act = () => AdminPinGuard.TryOverride("wrong", "Reason", "1234");
        act.Should().Throw<ValidationException>().WithMessage("Invalid admin PIN.");
    }

    [Fact]
    public void Test_04_CorrectPinWithBlankReasonThrows()
    {
        var act = () => AdminPinGuard.TryOverride("1234", " ", "1234");
        act.Should().Throw<ValidationException>().WithMessage("Admin reason is required for override.");
    }

    [Fact]
    public void Test_05_EmptyExpectedPinThrows()
    {
        var act = () => AdminPinGuard.TryOverride("1234", "Reason", "");
        act.Should().Throw<ValidationException>().WithMessage("Invalid admin PIN.");
    }

    [Fact]
    public void Test_06_ThirtyWrongAttemptsLockOutEvenCorrectPin()
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var act = () => AdminPinGuard.TryOverride("wrong", "Reason", "1234");
            act.Should().Throw<ValidationException>().WithMessage("Invalid admin PIN.");
        }

        var lockedOut = () => AdminPinGuard.TryOverride("1234", "Reason", "1234");
        lockedOut.Should().Throw<ValidationException>()
            .WithMessage("Too many admin PIN attempts. Try again in a minute.");
    }

    [Fact]
    public void Test_07_CorrectPinWorksAfterWindowLapses()
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var act = () => AdminPinGuard.TryOverride("wrong", "Reason", "1234");
            act.Should().Throw<ValidationException>();
        }

        AdminPinFailures.Elapsed = () => TimeSpan.FromHours(1) + TimeSpan.FromSeconds(61);
        AdminPinGuard.TryOverride("1234", "Reason", "1234").Should().BeTrue();
    }

    [Fact]
    public void Test_08_CorrectPinsNeverCauseLockout()
    {
        for (var attempt = 0; attempt < 100; attempt++)
            AdminPinGuard.TryOverride("1234", "Reason", "1234").Should().BeTrue();
    }

    [Fact]
    public async Task Test_09_WalkUpLineAddLocksOutAfterThirtyOneWrongPins()
    {
        using var db = MockDbContextFactory.Create();
        var plant = TestDataBuilder.CreatePlant(barcode: "BC-PIN", sku: "PIN-1");
        var customer = TestDataBuilder.CreateCustomer();
        var order = TestDataBuilder.CreateOrder(customer.Id, OrderStatus.Open, isWalkUp: true);
        db.PlantCatalogs.Add(plant);
        db.Customers.Add(customer);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var protection = new Mock<IInventoryProtectionService>();
        protection.Setup(p => p.ValidateWalkupLineAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>()))
            .ReturnsAsync((true, 100, (string?)null));
        var admin = new Mock<IAdminService>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AdminPin"] = "1234" })
            .Build();
        var service = new WalkUpService(db, protection.Object, admin.Object, config);
        var request = new AddWalkUpLineRequest { PlantCatalogId = plant.Id, QtyOrdered = 1 };

        for (var attempt = 0; attempt < 30; attempt++)
        {
            var act = () => service.AddWalkUpLineAsync(order.Id, request, "wrong", "Reason");
            await act.Should().ThrowAsync<ValidationException>().WithMessage("Invalid admin PIN.");
        }

        var lockedOut = () => service.AddWalkUpLineAsync(order.Id, request, "wrong", "Reason");
        await lockedOut.Should().ThrowAsync<ValidationException>()
            .WithMessage("Too many admin PIN attempts. Try again in a minute.");
    }

    [Fact]
    public void One_clients_failures_do_not_lock_out_another_client()
    {
        AdminPinGuard.ClientKey = "10.0.0.1";
        for (var attempt = 0; attempt < 30; attempt++)
            ((Action)(() => AdminPinGuard.TryOverride("wrong", "Reason", "1234"))).Should().Throw<ValidationException>();
        ((Action)(() => AdminPinGuard.TryOverride("1234", "Reason", "1234"))).Should().Throw<ValidationException>().WithMessage("Too many*");

        AdminPinGuard.ClientKey = "10.0.0.2";
        AdminPinGuard.TryOverride("1234", "Reason", "1234").Should().BeTrue();
    }

    [Fact]
    public void Filter_and_override_failures_share_one_client_budget()
    {
        for (var i = 0; i < 15; i++) AdminPinFailures.RecordFailure("10.0.0.3");
        AdminPinGuard.ClientKey = "10.0.0.3";
        for (var attempt = 0; attempt < 15; attempt++)
            ((Action)(() => AdminPinGuard.TryOverride("wrong", "Reason", "1234"))).Should().Throw<ValidationException>();
        AdminPinFailures.IsLockedOut("10.0.0.3").Should().BeTrue();
    }
}
