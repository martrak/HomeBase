using System.Linq.Expressions;
using Homebase.Data.Entities;
using Homebase.Data.Shared;
using Homebase.Data.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Data;

/// <summary>
/// Postgres through EF Core. Each entity's keys, indexes, column types and relationships live in its own
/// <c>Configurations/*Configuration.cs</c>; migrations are always scaffolded (<c>build-and-migrate.ps1</c>).
/// </summary>
public sealed class HomebaseDbContext(DbContextOptions<HomebaseDbContext> options, ICurrentUserService currentUser) : DbContext(options)
{
    public DbSet<Household> Households => Set<Household>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserLogin> UserLogins => Set<UserLogin>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<HouseholdMembership> HouseholdMemberships => Set<HouseholdMembership>();
    public DbSet<HouseholdInvite> HouseholdInvites => Set<HouseholdInvite>();
    public DbSet<CalendarDoc> CalendarDocs => Set<CalendarDoc>();
    public DbSet<ChangeLogEntry> ChangeLog => Set<ChangeLogEntry>();
    public DbSet<HouseholdWrite> HouseholdWrites => Set<HouseholdWrite>();
    public DbSet<Import> Imports => Set<Import>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<AssistantTurn> AssistantTurns => Set<AssistantTurn>();
    public DbSet<HouseholdUsage> HouseholdUsage => Set<HouseholdUsage>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<NotificationSent> NotificationsSent => Set<NotificationSent>();

    /// <summary>The household every <see cref="IHouseholdEntity"/> query is limited to. Read per query, so it
    /// follows the current user (or the system job's household) of this context's scope.</summary>
    internal long? CurrentHouseholdId => currentUser.HouseholdId;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(HomebaseDbContext).Assembly);

        // Cross-cutting, not per-entity configuration: every household-owned table only ever shows the current
        // household's rows. With no household in context, household tables show nothing.
        foreach (var type in modelBuilder.Model.GetEntityTypes().Where(t => typeof(IHouseholdEntity).IsAssignableFrom(t.ClrType)))
            type.SetQueryFilter(HouseholdFilter(type.ClrType));
    }

    private LambdaExpression HouseholdFilter(Type clrType)
    {
        // e => e.HouseholdId == this.CurrentHouseholdId (a nullable comparison: null matches nothing)
        var e = Expression.Parameter(clrType, "e");
        var householdId = Expression.Convert(Expression.Property(e, nameof(IHouseholdEntity.HouseholdId)), typeof(long?));
        var current = Expression.Property(Expression.Constant(this), nameof(CurrentHouseholdId));
        return Expression.Lambda(Expression.Equal(householdId, current), e);
    }
}
