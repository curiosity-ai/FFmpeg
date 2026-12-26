// Port of AV_QSORT of libavutil/qsort.h (LGPL-2.1-or-later).
namespace SharpFF.Codec;

/// <summary>
/// The sort of C, for places where the result depends on it: it is not stable, so that the order of equal elements is up to the algorithm,
/// and some comparisons are not even an order.
/// </summary>
internal static class QuickSort
{
    public static void Sort<T, TComparer>(Span<T> p, TComparer comparer) where TComparer : struct, IComparer<T>
    {
        Span<(int, int)> stack = stackalloc (int, int)[64];
        int sp = 1;
        stack[0] = (0, p.Length - 1);
        while (sp != 0)
        {
            var (start, end) = stack[--sp];
            while (start < end)
            {
                if (start >= end - 1)
                {
                    if (comparer.Compare(p[start], p[end]) > 0) (p[start], p[end]) = (p[end], p[start]);
                    break;
                }
                bool check = false;
                int right = end - 2, left = start + 1, mid = start + ((end - start) >> 1);
                if (comparer.Compare(p[start], p[end]) > 0)
                {
                    int s = comparer.Compare(p[end], p[mid]) > 0 ? mid : end;
                    (p[start], p[s]) = (p[s], p[start]);
                }
                else if (comparer.Compare(p[start], p[mid]) > 0) (p[start], p[mid]) = (p[mid], p[start]);
                else check = true;
                if (comparer.Compare(p[mid], p[end]) > 0)
                {
                    (p[mid], p[end]) = (p[end], p[mid]);
                    check = false;
                }
                if (start == end - 2) break;
                (p[end - 1], p[mid]) = (p[mid], p[end - 1]);
                while (left <= right)
                {
                    while (left <= right && comparer.Compare(p[left], p[end - 1]) < 0) left++;
                    while (left <= right && comparer.Compare(p[right], p[end - 1]) > 0) right--;
                    if (left <= right)
                    {
                        (p[left], p[right]) = (p[right], p[left]);
                        left++;
                        right--;
                    }
                }
                (p[end - 1], p[left]) = (p[left], p[end - 1]);
                if (check && (mid == left - 1 || mid == left))
                {
                    mid = start;
                    while (mid < end && comparer.Compare(p[mid], p[mid + 1]) <= 0) mid++;
                    if (mid == end) break;
                }
                if (end - left < left - start)
                {
                    stack[sp++] = (start, right);
                    start = left + 1;
                }
                else
                {
                    stack[sp++] = (left + 1, end);
                    end = right;
                }
            }
        }
    }
}
