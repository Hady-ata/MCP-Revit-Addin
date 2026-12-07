using System;
using System.Collections.Generic;
using System.Linq;

namespace MCP.Core.Utilities
{
    /// <summary>
    /// One page of a list result. Every list tool reads <c>limit</c> and <c>offset</c> the same way and
    /// reports <c>total</c>, <c>offset</c>, <c>returned</c> and, only while more remain, <c>nextOffset</c>.
    /// </summary>
    public sealed class Page<T>
    {
        public IReadOnlyList<T> Items { get; internal set; }
        public int Total { get; internal set; }
        public int Offset { get; internal set; }
        public int Returned => Items.Count;

        /// <summary>Offset of the next page, or null when this page reaches the end.</summary>
        public int? NextOffset => Offset + Returned < Total ? Offset + Returned : (int?)null;

        /// <summary>Writes the paging fields into a result object.</summary>
        public void WriteTo(IDictionary<string, object> result)
        {
            result["total"] = Total;
            result["offset"] = Offset;
            result["returned"] = Returned;
            if (NextOffset.HasValue) result["nextOffset"] = NextOffset.Value;
        }
    }

    public static class Paging
    {
        /// <summary>
        /// Cuts <paramref name="all"/> to the page asked for. <c>limit</c> 0 means everything from
        /// <c>offset</c>; a missing or negative limit means <paramref name="defaultLimit"/>.
        /// </summary>
        public static Page<T> Take<T>(IEnumerable<T> all, ParamReader args, int defaultLimit)
        {
            var list = all as IReadOnlyList<T> ?? all.ToList();
            var limit = args.GetInt("limit", defaultLimit);
            if (limit < 0) limit = defaultLimit;
            var offset = Math.Max(0, Math.Min(args.GetInt("offset", 0), list.Count));

            var items = limit == 0 ? list.Skip(offset) : list.Skip(offset).Take(limit);
            return new Page<T> { Items = items.ToList(), Total = list.Count, Offset = offset };
        }
    }
}
