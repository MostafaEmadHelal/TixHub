using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace TixHub.Api.Data;

public class AppDb(DbContextOptions<AppDb> options) : IdentityDbContext(options)
{
    public DbSet<Venue> Venues => Set<Venue>();
    public DbSet<Seat> Seats => Set<Seat>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<TicketCategory> Categories => Set<TicketCategory>();
    public DbSet<CategorySeat> CategorySeats => Set<CategorySeat>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderSeat> OrderSeats => Set<OrderSeat>();
    public DbSet<WaitlistEntry> Waitlist => Set<WaitlistEntry>();
    public DbSet<GateAssignment> GateAssignments => Set<GateAssignment>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<SentRecord> SentRecords => Set<SentRecord>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<GatewayRecord> GatewayRecords => Set<GatewayRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Seat>().Property(x => x.Section).HasMaxLength(50);
        b.Entity<Seat>().Property(x => x.Row).HasMaxLength(50);
        b.Entity<Seat>().HasIndex(x => new { x.VenueId, x.Section, x.Row, x.Number }).IsUnique();
        b.Entity<CategorySeat>().HasKey(x => new { x.EventId, x.SeatId });
        b.Entity<TicketCategory>().Property(x => x.Price).HasPrecision(18, 2);
        b.Entity<TicketCategory>().Property(x => x.EarlyBirdPrice).HasPrecision(18, 2);
        b.Entity<Order>().Property(x => x.Total).HasPrecision(18, 2);
        b.Entity<OrderSeat>().Property(x => x.Price).HasPrecision(18, 2);
        b.Entity<Payment>().Property(x => x.Id).HasMaxLength(100);
        b.Entity<Payment>().Property(x => x.Amount).HasPrecision(18, 2);
        b.Entity<GatewayRecord>().Property(x => x.Id).HasMaxLength(100);
        b.Entity<GatewayRecord>().Property(x => x.Amount).HasPrecision(18, 2);        
        b.Entity<OrderSeat>().HasIndex(x => new { x.EventId, x.SeatId }).IsUnique().HasFilter("[IsActive] = 1");
        b.Entity<OrderSeat>().Property(x => x.Code).HasMaxLength(64);
        b.Entity<OrderSeat>().HasIndex(x => x.Code).IsUnique();
        b.Entity<WaitlistEntry>().HasIndex(x => new { x.EventId, x.CustomerId }).IsUnique();
        b.Entity<GateAssignment>().HasKey(x => new { x.EventId, x.UserId });
        b.Entity<Message>().Property(x => x.Id).HasMaxLength(150);
        b.Entity<SentRecord>().Property(x => x.Id).HasMaxLength(150);
    }
}
