using System.Runtime.Intrinsics;

namespace RoomAcoustics.Core;

/// <summary>
/// A bounding-volume hierarchy over a room's triangles, so that a ray or a segment is tested against the few
/// triangles near its path rather than every triangle in the room. Built once, then read-only, so many threads can
/// query it at once. Ties between equally distant hits go to the lower triangle index, so a query's answer does not
/// depend on the order the tree is walked.
/// </summary>
internal sealed class TriangleBvh
{
    private const int LeafSize = 4;
    private const int LinearScanLimit = 32;
    private const double MinHitDistanceM = 1e-9;
    private const double BarycentricTolerance = 1e-12;

    private readonly FaceTriangle[] _triangles;
    private readonly int[] _order;
    private readonly Vec3[] _centroids;
    private readonly List<Node> _nodes = new();
    private Node[] _nodeArray = Array.Empty<Node>();
    private readonly Leaf[] _leaves; // the triangles in the order of _order, so that a leaf's lie side by side

    private struct Node
    {
        public Box Box;
        public int Left, Right;   // children, for an inner node
        public int Start, Count;  // a range of _order, for a leaf (Count > 0)
        public Vector256<double> Low, High; // its corners, with a little slack, for the hit test
        public int Axis;          // the axis an inner node is split along: its left child holds the lower half
    }

    /// <summary>A triangle ready for the hit test: a corner, the two edges from it, its face and its own index.</summary>
    private readonly record struct Leaf(Vec3 A, Vec3 Edge1, Vec3 Edge2, int Face, int Index);

    public TriangleBvh(IReadOnlyList<FaceTriangle> triangles)
    {
        _triangles = triangles.ToArray();
        _order = Enumerable.Range(0, _triangles.Length).ToArray();
        _centroids = _triangles.Select(t => Centroid(t)).ToArray();
        if (_triangles.Length > 0) Build(0, _triangles.Length, 0);
        _nodeArray = _nodes.ToArray();
        _leaves = _order.Select(i => (Triangle: _triangles[i], Index: i))
            .Select(t => new Leaf(t.Triangle.A, t.Triangle.B - t.Triangle.A, t.Triangle.C - t.Triangle.A, t.Triangle.Face, t.Index)).ToArray();
    }

    private int Build(int start, int end, int depth)
    {
        var node = new Node { Start = start, Count = end - start };
        var box = Box.Empty;
        for (var i = start; i < end; i++) box = box.With(_triangles[_order[i]]);
        node.Box = box;

        // the slack is so that triangles lying in a box face, or touching its edge, are not culled by rounding
        const double slack = 1e-9;
        node.Low = Vector256.Create(box.MinX - slack, box.MinY - slack, box.MinZ - slack, 0);
        node.High = Vector256.Create(box.MaxX + slack, box.MaxY + slack, box.MaxZ + slack, 0);

        var index = _nodes.Count;
        _nodes.Add(node);
        if (end - start <= LeafSize) return index;

        var (axis, middle) = Split(start, end, depth);
        var left = Build(start, middle, depth + 1);
        var right = Build(middle, end, depth + 1);

        var inner = _nodes[index];
        inner.Count = 0;
        inner.Left = left;
        inner.Right = right;
        inner.Axis = axis;
        _nodes[index] = inner;
        return index;
    }

    /// <summary>
    /// Puts a node's triangles in order along an axis and says where to divide them: where the two halves' boxes, each weighted by its triangles, have the least
    /// surface, as a ray meets a box in proportion to its surface (the surface area heuristic, MacDonald and Booth 1990). A room's triangles lie in its walls, so
    /// this gives each wall a thin box of its own. A branch that has gone deep is halved instead, which bounds the tree's depth.
    /// </summary>
    private (int Axis, int Middle) Split(int start, int end, int depth)
    {
        const int deep = 30;
        var count = end - start;
        var keys = new (double Key, int Index)[count];
        var sorted = new int[3][];
        var rightSurface = new double[count];
        var (bestAxis, bestMiddle, bestCost) = (0, count / 2, double.PositiveInfinity);
        for (var axis = 0; axis < 3; axis++)
        {
            // sorted by the centroid's coordinate, equal ones by triangle index, so the tree is the same every time; the keys are computed once rather than in the comparison
            for (var i = 0; i < count; i++) keys[i] = (Component(_centroids[_order[start + i]], axis), _order[start + i]);
            Array.Sort(keys);
            sorted[axis] = keys.Select(k => k.Index).ToArray();

            var box = Box.Empty;
            for (var i = count - 1; i > 0; i--) rightSurface[i] = (box = box.With(_triangles[keys[i].Index])).Surface;
            box = Box.Empty;
            for (var i = 1; i < count; i++)
            {
                box = box.With(_triangles[keys[i - 1].Index]);
                if (depth >= deep && i != count / 2) continue;
                var cost = i * box.Surface + (count - i) * rightSurface[i];
                if (cost < bestCost) (bestAxis, bestMiddle, bestCost) = (axis, i, cost);
            }
        }
        sorted[bestAxis].CopyTo(_order, start);
        return (bestAxis, start + bestMiddle);
    }

    private readonly record struct Box(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
    {
        public static readonly Box Empty = new(double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue);

        public Box With(in FaceTriangle t) => new(
            Math.Min(MinX, Math.Min(t.A.X, Math.Min(t.B.X, t.C.X))), Math.Min(MinY, Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y))), Math.Min(MinZ, Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z))),
            Math.Max(MaxX, Math.Max(t.A.X, Math.Max(t.B.X, t.C.X))), Math.Max(MaxY, Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y))), Math.Max(MaxZ, Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z))));

        /// <summary>Half the box's surface.</summary>
        public double Surface => (MaxX - MinX) * (MaxY - MinY) + (MaxY - MinY) * (MaxZ - MinZ) + (MaxZ - MinZ) * (MaxX - MinX);
    }

    private static Vec3 Centroid(FaceTriangle t) => (t.A + t.B + t.C) * (1.0 / 3);

    private static double Component(Vec3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    /// <summary>The nearest triangle hit by a ray, ignoring triangles of <paramref name="skipFace"/>; face -1 if none.</summary>
    public (double Length, int Face) Nearest(Vec3 origin, Vec3 direction, int skipFace)
    {
        var best = double.PositiveInfinity;
        var bestTriangle = -1;
        if (_nodeArray.Length == 0) return (best, -1);

        // For a handful of triangles, testing them all is faster than walking the tree.
        if (_triangles.Length <= LinearScanLimit)
        {
            TestLeaves(0, _leaves.Length, origin, direction, skipFace, ref best, ref bestTriangle);
            return bestTriangle < 0 ? (double.PositiveInfinity, -1) : (best, _triangles[bestTriangle].Face);
        }

        var (start4, inverse) = (Four(origin), Inverse(direction));
        Span<int> stack = stackalloc int[64];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodeArray[stack[--top]];
            if (!HitsBox(node, start4, inverse, best)) continue;

            if (node.Count > 0)
            {
                TestLeaves(node.Start, node.Count, origin, direction, skipFace, ref best, ref bestTriangle);
            }
            else
            {
                // the half the ray comes to first is searched first: a hit there rules out most of the other half
                var leftFirst = Component(direction, node.Axis) >= 0;
                stack[top++] = leftFirst ? node.Right : node.Left;
                stack[top++] = leftFirst ? node.Left : node.Right;
            }
        }
        return bestTriangle < 0 ? (double.PositiveInfinity, -1) : (best, _triangles[bestTriangle].Face);
    }

    private void TestLeaves(int start, int count, Vec3 origin, Vec3 direction, int skipFace, ref double best, ref int bestTriangle)
    {
        foreach (ref readonly var leaf in _leaves.AsSpan(start, count))
        {
            if (leaf.Face == skipFace || !TryHit(leaf, origin, direction, out var distance)) continue;
            if (distance < best || (distance == best && leaf.Index < bestTriangle))
            {
                best = distance;
                bestTriangle = leaf.Index;
            }
        }
    }

    /// <summary>True if any triangle crosses the segment strictly between <paramref name="margin"/> from each end.</summary>
    public bool IsBlocked(Vec3 from, Vec3 to, double margin)
    {
        var span = to - from;
        var length = span.Length;
        if (length <= 2 * margin || _nodeArray.Length == 0) return false;
        var direction = span * (1 / length);
        var limit = length - margin;
        var (start4, inverse) = (Four(from), Inverse(direction));

        Span<int> stack = stackalloc int[64];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodeArray[stack[--top]];
            if (!HitsBox(node, start4, inverse, limit)) continue;

            if (node.Count > 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                    if (TryHit(_leaves[i], from, direction, out var distance) && distance > margin && distance < limit)
                        return true;
            }
            else
            {
                stack[top++] = node.Right;
                stack[top++] = node.Left;
            }
        }
        return false;
    }

    /// <summary>The number of triangle crossings along a ray: odd when the origin is inside a closed surface.</summary>
    public int CountCrossings(Vec3 origin, Vec3 direction)
    {
        var count = 0;
        if (_nodeArray.Length == 0) return 0;
        var (start4, inverse) = (Four(origin), Inverse(direction));

        Span<int> stack = stackalloc int[64];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodeArray[stack[--top]];
            if (!HitsBox(node, start4, inverse, double.PositiveInfinity)) continue;

            if (node.Count > 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                    if (TryHit(_leaves[i], origin, direction, out _))
                        count++;
            }
            else
            {
                stack[top++] = node.Right;
                stack[top++] = node.Left;
            }
        }
        return count;
    }

    /// <summary>
    /// The smallest of <paramref name="distance"/> over all the triangles, found without visiting those whose bounding box is farther away than the best so far.
    /// The answer is the same number a loop over every triangle would give.
    /// </summary>
    public double NearestDistance(Vec3 point, Func<Vec3, FaceTriangle, double> distance)
    {
        var best = double.PositiveInfinity;
        if (_nodeArray.Length == 0) return best;

        Span<int> stack = stackalloc int[64];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref _nodeArray[stack[--top]];
            // pruned only when the box is clearly farther than the best, so rounding in the box distance can never hide a nearer triangle
            if (BoxDistance(node.Box, point) > best * (1 + 1e-9) + 1e-12) continue;

            if (node.Count > 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                    best = Math.Min(best, distance(point, _triangles[_order[i]]));
            }
            else
            {
                // the nearer child last, so it is searched first and sets a tight bound for the other
                var left = BoxDistance(_nodeArray[node.Left].Box, point);
                var right = BoxDistance(_nodeArray[node.Right].Box, point);
                if (left <= right) { stack[top++] = node.Right; stack[top++] = node.Left; }
                else { stack[top++] = node.Left; stack[top++] = node.Right; }
            }
        }
        return best;
    }

    private static double BoxDistance(in Box box, Vec3 p)
    {
        var dx = Math.Max(Math.Max(box.MinX - p.X, p.X - box.MaxX), 0);
        var dy = Math.Max(Math.Max(box.MinY - p.Y, p.Y - box.MaxY), 0);
        var dz = Math.Max(Math.Max(box.MinZ - p.Z, p.Z - box.MaxZ), 0);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static Vector256<double> Four(Vec3 v) => Vector256.Create(v.X, v.Y, v.Z, 0);

    /// <summary>One over each component, so that a box is tested without dividing (endless for a component of 0).</summary>
    private static Vector256<double> Inverse(Vec3 direction) => Vector256.Create(1 / direction.X, 1 / direction.Y, 1 / direction.Z, 0);

    /// <summary>Whether a ray enters a box within <paramref name="limit"/>: the three pairs of sides are tested at once.</summary>
    private static bool HitsBox(in Node box, Vector256<double> origin, Vector256<double> inverse, double limit)
    {
        var t1 = (box.Low - origin) * inverse;
        var t2 = (box.High - origin) * inverse;
        var enter = Vector256.Min(t1, t2);
        var leave = Vector256.Max(t1, t2);
        var last = Math.Max(Math.Max(enter[0], enter[1]), Math.Max(enter[2], 0));
        var first = Math.Min(Math.Min(leave[0], leave[1]), Math.Min(leave[2], limit));
        return last <= first;
    }

    /// <summary>Möller-Trumbore ray/triangle intersection.</summary>
    private static bool TryHit(in Leaf t, Vec3 origin, Vec3 direction, out double distance)
    {
        distance = 0;
        Vec3 e1 = t.Edge1, e2 = t.Edge2;
        var p = direction.Cross(e2);
        var det = e1.Dot(p);
        if (Math.Abs(det) < 1e-15) return false;
        var inv = 1 / det;
        var s = origin - t.A;
        var u = s.Dot(p) * inv;
        if (u < -BarycentricTolerance || u > 1 + BarycentricTolerance) return false;
        var q = s.Cross(e1);
        var v = direction.Dot(q) * inv;
        if (v < -BarycentricTolerance || u + v > 1 + BarycentricTolerance) return false;
        distance = e2.Dot(q) * inv;
        return distance > MinHitDistanceM;
    }
}
