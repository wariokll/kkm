using Xunit;

namespace Retail.BackOffice.Tests;

public sealed class StockReplayTests
{
    private static readonly ReplayKey Source = new(Guid.CreateVersion7(),Guid.CreateVersion7());
    private static readonly ReplayKey Target = new(Guid.CreateVersion7(),Source.Product);
    private static readonly ReplayLot Original = new(101,Source,Guid.CreateVersion7(),"receipt",1599,
        new DateOnly(2031,6,12),null,null,null);
    private static readonly ReplayLot Derived = Original with { Id = 102, Key = Target, Parent = Original.Id };

    [Fact]
    public void RebuildUsesSignedMovementsAndKeepsDepletedLotAcrossTransferAndReversal()
    {
        (ReplayLot Lot,long Delta)[] events =
        [
            (Original,5000), (Original,-1000), // receipt and sale
            (Original,-1500), (Derived,1500), // transfer
            (Original,1500), (Derived,-1500), // reversal of transfer
            (Original,200), (Original,-500) // return and write-off
        ];
        static StockProjection Apply(IEnumerable<(ReplayLot Lot,long Delta)> stream)
        {
            var projection = new StockProjection();
            foreach (var (lot,step) in stream) projection.Apply(lot,step);
            return projection;
        }

        var projection = Apply(events);
        Assert.Equal(8,projection.MovementCount);
        Assert.Equal(3700,projection.Stock()[Source]);
        Assert.Equal(0,projection.Stock()[Target]);
        Assert.Equal(new LotBalance(Derived,0),projection.Lots[Derived.Id]);
        Assert.Equal(Original.Expiration,projection.Lots[Derived.Id].Lot.Expiration);
        Assert.Equal(Original.Id,projection.Lots[Derived.Id].Lot.Parent);
        Assert.Equal(Original.UnitCostKopecks,projection.Lots[Derived.Id].Lot.UnitCostKopecks);
        Assert.Equal(projection.Fingerprint(),Apply(events.Reverse()).Fingerprint());
    }

    [Fact]
    public void ComparisonRejectsMissingZeroStockKeyAndMissingLotHistory()
    {
        var replay = new StockProjection();
        replay.Apply(Original,1000);
        replay.Apply(Derived,500);
        replay.Apply(Derived,-500);
        var actual = new Dictionary<long,LotBalance>(replay.Lots);
        var extra = Derived with { Id = 103 };
        actual.Add(extra.Id,new(extra,0));
        var index = new Dictionary<ReplayKey,decimal> { [Source] = 1000 };
        var differences = StockReplay.Compare(replay,actual,replay.Stock(),index);
        Assert.Contains(differences,issue => issue.Lot == extra.Id && issue.Replayed is null);
        Assert.Contains(differences,issue => issue.Key == Target && issue.Lot is null && issue.Replayed == 0 && issue.Source is null);
        Assert.Equal(2,differences.Count);
    }

    [Fact]
    public void DetectsNegativeLotsOverflowsAndConflictingMetadata()
    {
        var replay = new StockProjection();
        replay.Apply(Original,long.MaxValue);
        replay.Apply(Original,1);
        replay.Apply(Derived,-300);
        Assert.Throws<InvalidDataException>(() => replay.Apply(Original with { Origin = Guid.CreateVersion7() }, 1000));
        Assert.Throws<InvalidDataException>(() => replay.Apply(Original, 0));
        var stock = replay.Stock();
        var issues = StockReplay.Compare(replay,replay.Lots,stock,stock);
        Assert.Contains(issues,issue => issue.Lot == Derived.Id && issue.Replayed == -300);
        Assert.Contains(issues,issue => issue.Lot == Original.Id && issue.Replayed > long.MaxValue);
        Assert.Contains(issues,issue => issue.Key == Source && issue.Lot is null && issue.Replayed > long.MaxValue);
    }
}
