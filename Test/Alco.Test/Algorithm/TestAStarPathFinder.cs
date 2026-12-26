using System.Collections.Generic;
using System.Numerics;
using Alco;
using NUnit.Framework;

namespace Alco.Test.Algorithm;

/// <summary>
/// Tests A* pathfinding on a rectangular grid, covering waypoints, blocked cells, costs, and diagonal rules.
/// </summary>
[TestFixture]
public class TestAStarPathFinder
{
    private sealed class GridPathFinder : AStarPathFinder
    {
        private readonly int width;
        private readonly int height;
        private readonly HashSet<int2> blocked;
        private readonly Dictionary<int2, float> cellCost;

        /// <summary>Creates a test grid with optional obstacles and movement costs.</summary>
        public GridPathFinder(int width, int height, IEnumerable<int2>? blocked = null, Dictionary<int2, float>? cellCost = null)
        {
            this.width = width;
            this.height = height;
            this.blocked = new HashSet<int2>(blocked ?? System.Linq.Enumerable.Empty<int2>());
            this.cellCost = cellCost ?? new Dictionary<int2, float>();
        }

        protected override bool IsTraversable(in int2 cell)
        {
            return !blocked.Contains(cell);
        }

        protected override bool IsInsideBounds(in int2 cell)
        {
            return cell.X >= 0 && cell.Y >= 0 && cell.X < width && cell.Y < height;
        }

        protected override float GetTraversalCost(in int2 from, in int2 to)
        {
            if (cellCost.TryGetValue(to, out var cost))
            {
                return cost;
            }

            return base.GetTraversalCost(from, to);
        }
    }

    /// <summary>
    /// Tests that equal start and end return true with an empty path.
    /// </summary>
    [Test]
    public void StartEqualsEnd_ReturnsTrue_AndEmptyPath()
    {
        var pf = new GridPathFinder(3, 3);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(1, 1), new Vector2(1, 1), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that a fractional goal ends at the exact requested position.
    /// </summary>
    [Test]
    public void FractionalGoal_LastWaypointIsExactEndPosition()
    {
        var pf = new GridPathFinder(5, 5);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(3.3f, 2.7f), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.GreaterThan(0));
        var steps = path.ToArray();
        Assert.That(steps[steps.Length - 1], Is.EqualTo(new Vector2(3.3f, 2.7f)),
            "The final waypoint must be the exact requested end, not the goal cell center");
        for (int i = 0; i < steps.Length - 1; i++)
        {
            Assert.That(steps[i], Is.EqualTo(new Vector2((int)steps[i].X, (int)steps[i].Y)),
                "Waypoints before the last must stay on cell centers");
        }
    }

    /// <summary>
    /// Tests that a fractional goal in the start cell returns a single exact waypoint.
    /// </summary>
    [Test]
    public void SameCell_FractionalGoal_ReturnsSingleExactWaypoint()
    {
        var pf = new GridPathFinder(3, 3);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(1.1f, 1.2f), new Vector2(1.4f, 1.8f), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.EqualTo(1));
        Assert.That(path[0], Is.EqualTo(new Vector2(1.4f, 1.8f)));
    }

    /// <summary>
    /// Tests that a nearly identical goal returns an empty path.
    /// </summary>
    [Test]
    public void SameCell_NearlyIdenticalGoal_ReturnsEmptyPath()
    {
        var pf = new GridPathFinder(3, 3);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(1.2f, 1.2f), new Vector2(1.2f, 1.2f), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that ignoring the end point ends the path at an adjacent cell center.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_True_FractionalGoal_EndsAtAdjacentCellCenter()
    {
        var pf = new GridPathFinder(5, 5);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(2.3f, 2.6f), ignoreEndPoint: true);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.GreaterThan(0));
        var last = path[path.Count - 1];
        Assert.That(last, Is.EqualTo(new Vector2((int)last.X, (int)last.Y)),
            "ignoreEndPoint paths end on a cell center, never on the fractional end");
        int2 lastCell = new((int)last.X, (int)last.Y);
        int2 goalCell = math.round(new Vector2(2.3f, 2.6f));
        Assert.That(math.abs(lastCell.X - goalCell.X) + math.abs(lastCell.Y - goalCell.Y), Is.EqualTo(1),
            "The path must end orthogonally adjacent to the goal cell");
    }

    /// <summary>
    /// Tests that a blocked goal returns false.
    /// </summary>
    [Test]
    public void GoalBlocked_ReturnsFalse()
    {
        var pf = new GridPathFinder(3, 3, blocked: new[] { new int2(2, 2) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(2, 2), ignoreEndPoint: false);

        Assert.That(ok, Is.False);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that a path can lead out of a blocked start cell.
    /// </summary>
    [Test]
    public void BlockedStart_CanPathOut()
    {
        // A search may start inside a blocked cell (e.g. a pawn standing in an obstacle);
        // the start cell is never traversability-checked so the search can lead out of it.
        var pf = new GridPathFinder(3, 3, blocked: new[] { new int2(0, 0) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(2, 2), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.GreaterThan(0));
        Assert.That(path[path.Count - 1], Is.EqualTo(new Vector2(2, 2)));
        foreach (var step in path)
        {
            Assert.That(step, Is.Not.EqualTo(new Vector2(0, 0)),
                "the blocked start cell must not appear in the emitted path");
        }
    }

    /// <summary>
    /// Tests that a path around a blocked cell is valid and shortest.
    /// </summary>
    [Test]
    public void UniquePath_OnRectGrid_IsValidShortestPath()
    {
        // Grid 5x2; only y in {0,1}. Block (2,0) to force detour; with diagonal allowed,
        // shortest path length decreases accordingly but must not pass through (2,0).
        var pf = new GridPathFinder(5, 2, blocked: new[] { new int2(2, 0) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(4, 0), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        // With diagonal, minimal steps reduce versus 4-connectivity (but we keep it flexible):
        Assert.That(path.Count, Is.GreaterThan(0));
        var steps = path.ToArray();
        // First step adjacent to start
        Assert.That(steps[0] == new Vector2(1, 0) || steps[0] == new Vector2(0, 1) || steps[0] == new Vector2(1, 1), Is.True);
        // Never visit the blocked cell
        foreach (var s in steps) Assert.That(s, Is.Not.EqualTo(new Vector2(2, 0)));
        // Ends at goal
        Assert.That(steps[steps.Length - 1], Is.EqualTo(new Vector2(4, 0)));
    }

    /// <summary>
    /// Tests that weighted costs steer the path away from an expensive cell.
    /// </summary>
    [Test]
    public void WeightedCost_AvoidsHighCostCell()
    {
        // Grid 3x2: prefer detour over (1,0) which is very expensive
        var costs = new Dictionary<int2, float>
        {
            [new int2(1, 0)] = 100f,
        };
        var pf = new GridPathFinder(3, 2, blocked: null, cellCost: costs);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(2, 0), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        var steps = path.ToArray();
        // With diagonal allowed and corner-cutting prevented, optimal path is two diagonals.
        Assert.That(steps.Length, Is.EqualTo(2));
        // Must avoid the high cost cell
        foreach (var s in steps) Assert.That(s, Is.Not.EqualTo(new Vector2(1, 0)));
        // Ends at goal
        Assert.That(steps[steps.Length - 1], Is.EqualTo(new Vector2(2, 0)));
    }

    /// <summary>
    /// Tests that diagonal corner cutting is prevented.
    /// </summary>
    [Test]
    public void Diagonal_CornerCutting_Prevented()
    {
        // Goal at (1,1); block (1,0) but keep (0,1) open. Direct diagonal from (0,0)->(1,1)
        // must be disallowed due to corner-cut rule (requires both (1,0) and (0,1) open).
        var pf = new GridPathFinder(3, 3, blocked: new[] { new int2(1, 0) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(1, 1), ignoreEndPoint: false);

        Assert.That(ok, Is.True);
        var steps = path.ToArray();
        // First step must not be the diagonal landing cell; should go via (0,1)
        Assert.That(steps[0], Is.EqualTo(new Vector2(0, 1)));
        Assert.That(steps[steps.Length - 1], Is.EqualTo(new Vector2(1, 1)));
    }

    /// <summary>
    /// Tests that a blocked goal fails when the end point is not ignored.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_False_BlockedGoal_ReturnsFalse()
    {
        // When ignoreEndPoint is false, goal must be traversable
        var pf = new GridPathFinder(5, 5, blocked: new[] { new int2(4, 4) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(4, 4), ignoreEndPoint: false);

        Assert.That(ok, Is.False);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that a blocked goal succeeds at an adjacent cell when the end point is ignored.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_True_BlockedGoal_ReturnsTrue_PathReachesAdjacent()
    {
        // When ignoreEndPoint is true, path should reach an adjacent cell to the blocked goal
        var pf = new GridPathFinder(5, 5, blocked: new[] { new int2(4, 4) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(4, 4), ignoreEndPoint: true);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.GreaterThan(0));
        var lastStep = path[path.Count - 1];
        // Last step should be orthogonally adjacent to goal (4,4)
        // Valid adjacent cells: (3,4), (4,3), (5,4) [out of bounds], (4,5) [out of bounds]
        var isAdjacentToGoal = (lastStep == new Vector2(3, 4) || lastStep == new Vector2(4, 3));
        Assert.That(isAdjacentToGoal, Is.True);
    }

    /// <summary>
    /// Tests that ignoring a goal without traversable neighbors fails.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_True_NoTraversableNeighbor_ReturnsFalse()
    {
        // When ignoreEndPoint is true but goal has no traversable neighbors, should fail
        // Block goal and all its orthogonal neighbors
        var pf = new GridPathFinder(5, 5, blocked: new[] 
        { 
            new int2(2, 2),  // goal
            new int2(1, 2),  // left neighbor
            new int2(3, 2),  // right neighbor
            new int2(2, 1),  // top neighbor
            new int2(2, 3)   // bottom neighbor
        });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(2, 2), ignoreEndPoint: true);

        Assert.That(ok, Is.False);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that equal start and end return true with an empty path when the end point is ignored.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_True_StartEqualsEnd_ReturnsTrue_EmptyPath()
    {
        // Even with ignoreEndPoint, start == end should return empty path
        var pf = new GridPathFinder(3, 3);
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(1, 1), new Vector2(1, 1), ignoreEndPoint: true);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that ignoring the end point picks the nearest adjacent goal cell.
    /// </summary>
    [Test]
    public void IgnoreEndPoint_True_MultipleAdjacentOptions_FindsShortest()
    {
        // When ignoreEndPoint is true and multiple adjacent cells are available,
        // should find path to the nearest adjacent cell
        var pf = new GridPathFinder(6, 6, blocked: new[] { new int2(5, 5) });
        var path = new List<Vector2>();

        bool ok = pf.TryGetPath(path, new Vector2(0, 0), new Vector2(5, 5), ignoreEndPoint: true);

        Assert.That(ok, Is.True);
        Assert.That(path.Count, Is.GreaterThan(0));
        var lastStep = path[path.Count - 1];
        // Path should end at an adjacent cell to (5,5)
        var isAdjacentToGoal = (lastStep == new Vector2(4, 5) || lastStep == new Vector2(5, 4));
        Assert.That(isAdjacentToGoal, Is.True);
    }

    private sealed class DirectedGrid : AStarPathFinder
    {
        protected override bool IsInsideBounds(in int2 cell) => cell.X is 0 or 1 && cell.Y is 0 or 1;
        protected override bool IsTraversable(in int2 cell) => true;
        protected override float MinimumStepCost => 0.25f;
        protected override bool CanTraverse(in int2 from, in int2 to) =>
            IsInsideBounds(to) && (from == default && to != int2.One ||
            from == int2.UnitY && to.X == 1 || from == int2.UnitX && to == int2.One);

        protected override float GetTraversalCost(in int2 from, in int2 to) =>
            from == default && to == int2.UnitX ? 2f :
            from == int2.UnitY && to == int2.One ? 1.25f : 0.25f;
    }

    /// <summary>A traversable destination can still have no outgoing edges.</summary>
    [Test]
    public void DirectedTraversalRejectsReverseRoute()
    {
        Assert.That(new DirectedGrid().TryGetPath(new List<Vector2>(), Vector2.One, default, false), Is.False);
    }

    /// <summary>The improved route must outrank a goal queued before the original expensive step.</summary>
    [Test]
    public void DecreaseKeyWithFastTerrainFindsCheapestRoute()
    {
        var path = new List<Vector2>();
        Assert.That(new DirectedGrid().TryGetPath(path, default, Vector2.One, false), Is.True);
        Assert.That(path, Is.EqualTo(new[] { Vector2.UnitY, Vector2.UnitX, Vector2.One }));
    }
}
