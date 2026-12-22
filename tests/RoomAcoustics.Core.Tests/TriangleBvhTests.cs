using RoomAcoustics.Core;
using Xunit;

namespace RoomAcoustics.Core.Tests;

public class TriangleBvhTests
{
    [Theory]
    [InlineData(20)]  // few enough to be tested one by one
    [InlineData(600)] // a tree
    public void TheNearestHit_IsThatOfTestingEveryTriangle(int count)
    {
        var random = new Random(5);
        Vec3 Point() => new(10 * random.NextDouble(), 10 * random.NextDouble(), 10 * random.NextDouble());
        Vec3 Near(Vec3 p) => p + (Point() - new Vec3(5, 5, 5)) * 0.2;
        var triangles = Enumerable.Range(0, count).Select(i => { var a = Point(); return new FaceTriangle(a, Near(a), Near(a), i); }).ToArray();
        var tree = new TriangleBvh(triangles);
        var alone = triangles.Select(t => new TriangleBvh(new[] { t })).ToArray();

        var hits = 0;
        for (var i = 0; i < 400; i++)
        {
            var origin = Point();
            // every fourth ray runs along an axis, either way, where a component is 0
            var direction = (i % 8) switch { 0 => new Vec3(0, 0, -1), 4 => new Vec3(1, 0, 0), _ => (Point() - origin).Normalized() };
            var skip = random.Next(count);
            var expected = alone.Select(t => t.Nearest(origin, direction, skip)).MinBy(h => h.Length);
            Assert.Equal(expected, tree.Nearest(origin, direction, skip));
            if (expected.Face >= 0) hits++;
            Assert.Equal(alone.Sum(t => t.CountCrossings(origin, direction)), tree.CountCrossings(origin, direction));
            var to = Point();
            Assert.Equal(alone.Any(t => t.IsBlocked(origin, to, 0.01)), tree.IsBlocked(origin, to, 0.01));
        }
        Assert.True(hits > 0);
    }
}
