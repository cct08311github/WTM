using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WalkingTec.Mvvm.Core
{
    /// <summary>
    /// Which fields the request carried for each row of a collection, read from the keys of <see cref="BaseVM.FC"/> (<c>{collection}[{index}].{field}</c>).
    /// Used by every path that updates only the posted fields of the rows: the child rows of <see cref="BaseCRUDVM{TModel}"/> and the list edit of
    /// <see cref="BasePagedListVM{TModel, TSearcher}"/>, including its check of newly linked files, so that they always agree.
    /// </summary>
    internal static class PostedRowFields
    {
        /// <summary>
        /// The posted fields of each item of <paramref name="rows"/>, in the same order. A row is found by the id the request carried for it, so that server code
        /// may reorder or remove rows before the save; a request without a usable id is matched by position. A row the request says nothing about
        /// (for example when code sets only the keys of index 0) gets the fields of index 0, which is what every row got before.
        /// </summary>
        /// <param name="fc">the posted keys and values</param>
        /// <param name="collection">the key of the collection, for example <c>Entity.Majors</c></param>
        /// <param name="rows">the rows that are saved</param>
        /// <param name="comparer">how the collection key and the field names are compared</param>
        public static IReadOnlyList<ISet<string>> For(IDictionary<string, object> fc, string collection, IEnumerable<TopBasePoco> rows, StringComparer comparer)
        {
            var fields = new Dictionary<int, HashSet<string>>();
            var ids = new Dictionary<int, string>();
            var prefix = collection + "[";
            foreach (var item in fc)
            {
                if (item.Key.Length <= prefix.Length || comparer.Equals(item.Key.Substring(0, prefix.Length), prefix) == false)
                {
                    continue;
                }
                var end = item.Key.IndexOf("].", prefix.Length, StringComparison.Ordinal);
                if (end < 0 || int.TryParse(item.Key.AsSpan(prefix.Length, end - prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index) == false)
                {
                    continue;
                }
                if (fields.TryGetValue(index, out var names) == false)
                {
                    fields[index] = names = new HashSet<string>(comparer);
                }
                var name = item.Key.Substring(end + 2);
                names.Add(name);
                if (string.Equals(name, "ID", StringComparison.OrdinalIgnoreCase))
                {
                    ids[index] = Normalize(item.Value);
                }
            }

            var rowIds = rows.Select(x => Normalize(x.GetID())).ToList();
            var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rowIds.Count; i++)
            {
                if (rowIds[i] != null)
                {
                    positions.TryAdd(rowIds[i], i);
                }
            }
            var result = new ISet<string>[rowIds.Count];
            var taken = new HashSet<int>();
            foreach (var id in ids.OrderBy(x => x.Key))
            {
                if (id.Value != null && positions.TryGetValue(id.Value, out var position) && result[position] == null)
                {
                    result[position] = fields[id.Key];
                    taken.Add(id.Key);
                }
            }
            fields.TryGetValue(0, out var first);
            for (var i = 0; i < result.Length; i++)
            {
                if (result[i] == null)
                {
                    result[i] = taken.Contains(i) == false && fields.TryGetValue(i, out var own) ? own : first ?? new HashSet<string>(comparer);
                }
            }
            return result;
        }

        /// <summary>The text of an id in one form, whatever notation the request used for a Guid; null when there is none.</summary>
        private static string Normalize(object id)
        {
            var text = id?.ToString()?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            return Guid.TryParse(text, out var guid) ? guid.ToString() : text;
        }
    }
}
