using FluentAssertions;
using FluentValidation;
using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace HamptonHawksPlantSales.Tests.Orders;

/// <summary>Close Sale also covers the generic order routes when they make a walk-up sale.</summary>
public class OrderServiceSaleClosedTests
{
    private static OrderService Svc(AppDbContext db, bool closed)
    {
        var admin = new Mock<IAdminService>();
        admin.Setup(a => a.IsSaleClosedAsync()).ReturnsAsync(closed);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AdminPin"] = "1234" }).Build();
        return new OrderService(db, new InventoryProtectionService(db), admin.Object, config);
    }

    [Fact]
    public async Task Create_WalkUp_WhenClosed_IsRefused()
    {
        using var db = MockDbContextFactory.Create();
        var customer = TestDataBuilder.CreateCustomer();
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var act = () => Svc(db, true).CreateAsync(new CreateOrderRequest { CustomerId = customer.Id, IsWalkUp = true });

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*closed*");
        (await db.Orders.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Create_PreOrder_WhenClosed_StillWorks()
    {
        using var db = MockDbContextFactory.Create();
        var customer = TestDataBuilder.CreateCustomer();
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var created = await Svc(db, true).CreateAsync(new CreateOrderRequest { CustomerId = customer.Id });

        created.IsWalkUp.Should().BeFalse();
    }

    [Fact]
    public async Task Update_TurningPreOrderIntoWalkUp_WhenClosed_IsRefused()
    {
        using var db = MockDbContextFactory.Create();
        var customer = TestDataBuilder.CreateCustomer();
        var order = TestDataBuilder.CreateOrder(customer.Id, OrderStatus.Open);
        db.Customers.Add(customer);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var act = () => Svc(db, true).UpdateAsync(order.Id, new UpdateOrderRequest
        {
            CustomerId = customer.Id, Status = OrderStatus.Open, IsWalkUp = true
        });

        await act.Should().ThrowAsync<ValidationException>().WithMessage("*closed*");
    }
}
