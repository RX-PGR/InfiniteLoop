using System.Text.RegularExpressions;
using MongoDB.Bson;

namespace AscNet.Common.Database.Sqlite;

internal static class BsonQueryEngine
{
    internal static bool Matches(BsonDocument doc, BsonDocument? filter)
    {
        if (filter is null || filter.ElementCount == 0)
            return true;

        foreach (BsonElement element in filter)
        {
            string name = element.Name;
            BsonValue value = element.Value;
            switch (name)
            {
                case "$and":
                    if (value is not BsonArray andArr)
                        return false;
                    foreach (BsonValue sub in andArr)
                    {
                        if (sub is not BsonDocument subDoc || !Matches(doc, subDoc))
                            return false;
                    }
                    break;

                case "$or":
                    if (value is not BsonArray orArr)
                        return false;
                    bool anyOr = false;
                    foreach (BsonValue sub in orArr)
                    {
                        if (sub is BsonDocument subDoc && Matches(doc, subDoc))
                        {
                            anyOr = true;
                            break;
                        }
                    }
                    if (!anyOr)
                        return false;
                    break;

                case "$nor":
                    if (value is not BsonArray norArr)
                        return false;
                    foreach (BsonValue sub in norArr)
                    {
                        if (sub is BsonDocument subDoc && Matches(doc, subDoc))
                            return false;
                    }
                    break;

                case "$expr":
                case "$comment":
                    break;

                default:
                    if (!MatchesFieldCondition(doc, name, value))
                        return false;
                    break;
            }
        }
        return true;
    }

    private static bool MatchesFieldCondition(BsonDocument doc, string path, BsonValue condition)
    {
        List<BsonValue> candidates = ResolveFieldValues(doc, path, out bool pathExisted);

        if (condition is BsonDocument condDoc && condDoc.Elements.Any(e => e.Name.StartsWith('$')))
        {
            foreach (BsonElement op in condDoc)
            {
                if (!EvaluateOperator(op.Name, op.Value, candidates, pathExisted))
                    return false;
            }
            return true;
        }

        if (condition is BsonRegularExpression regex)
            return candidates.Any(c => c.IsString && RegexMatch(c.AsString, regex.Pattern, regex.Options));

        return MatchesEquality(candidates, pathExisted, condition);
    }

    private static bool EvaluateOperator(string op, BsonValue arg, List<BsonValue> candidates, bool pathExisted)
    {
        switch (op)
        {
            case "$eq":
                return MatchesEquality(candidates, pathExisted, arg);

            case "$ne":
                return !MatchesEquality(candidates, pathExisted, arg);

            case "$in":
                if (arg is not BsonArray inArr)
                    return false;
                return inArr.Any(target => target is BsonRegularExpression rx
                    ? candidates.Any(c => c.IsString && RegexMatch(c.AsString, rx.Pattern, rx.Options))
                    : MatchesEquality(candidates, pathExisted, target));

            case "$nin":
                if (arg is not BsonArray ninArr)
                    return false;
                return !ninArr.Any(target => target is BsonRegularExpression rx
                    ? candidates.Any(c => c.IsString && RegexMatch(c.AsString, rx.Pattern, rx.Options))
                    : MatchesEquality(candidates, pathExisted, target));

            case "$exists":
                return arg.ToBoolean() ? pathExisted : !pathExisted;

            case "$not":
                if (arg is BsonRegularExpression notRx)
                    return !candidates.Any(c => c.IsString && RegexMatch(c.AsString, notRx.Pattern, notRx.Options));
                if (arg is BsonDocument notDoc)
                {
                    foreach (BsonElement sub in notDoc)
                    {
                        if (!EvaluateOperator(sub.Name, sub.Value, candidates, pathExisted))
                            return true;
                    }
                    return false;
                }
                return false;

            case "$gt":
                return candidates.Any(c => TryCompareSameCategory(c, arg, out int cmp) && cmp > 0);
            case "$gte":
                return candidates.Any(c => TryCompareSameCategory(c, arg, out int cmp) && cmp >= 0);
            case "$lt":
                return candidates.Any(c => TryCompareSameCategory(c, arg, out int cmp) && cmp < 0);
            case "$lte":
                return candidates.Any(c => TryCompareSameCategory(c, arg, out int cmp) && cmp <= 0);

            case "$size":
                int targetSize = arg.ToInt32();
                return candidates.Any(c => c is BsonArray arr && arr.Count == targetSize);

            case "$all":
                if (arg is not BsonArray allArr)
                    return false;
                return candidates.Any(c => c is BsonArray arr && allArr.All(req => arr.Any(elem => ValuesEqual(elem, req))));

            case "$elemMatch":
                if (arg is not BsonDocument elemFilter)
                    return false;
                foreach (BsonValue c in candidates)
                {
                    if (c is not BsonArray arr)
                        continue;
                    foreach (BsonValue item in arr)
                    {
                        if (item is BsonDocument itemDoc)
                        {
                            if (Matches(itemDoc, elemFilter))
                                return true;
                        }
                        else if (MatchesScalarOperators(item, elemFilter))
                        {
                            return true;
                        }
                    }
                }
                return false;

            case "$regex":
                string pattern = arg.IsBsonRegularExpression ? arg.AsBsonRegularExpression.Pattern : arg.ToString() ?? string.Empty;
                string options = arg.IsBsonRegularExpression ? arg.AsBsonRegularExpression.Options : string.Empty;
                return candidates.Any(c => c.IsString && RegexMatch(c.AsString, pattern, options));

            case "$options":
                return true; // Handled alongside $regex if needed; standalone $options is ignored.

            case "$type":
                return candidates.Any(c => MatchesBsonType(c, arg));

            default:
                return false;
        }
    }

    private static bool MatchesScalarOperators(BsonValue scalar, BsonDocument filterDoc)
    {
        List<BsonValue> list = [scalar];
        foreach (BsonElement op in filterDoc)
        {
            if (op.Name.StartsWith('$'))
            {
                if (!EvaluateOperator(op.Name, op.Value, list, true))
                    return false;
            }
            else if (scalar is not BsonDocument sd || !MatchesFieldCondition(sd, op.Name, op.Value))
            {
                return false;
            }
        }
        return true;
    }

    private static bool MatchesEquality(List<BsonValue> candidates, bool pathExisted, BsonValue target)
    {
        if (target.IsBsonNull)
            return !pathExisted || candidates.Any(c => c.IsBsonNull);

        foreach (BsonValue c in candidates)
        {
            if (ValuesEqual(c, target))
                return true;
            if (c is BsonArray arr && target is not BsonArray)
            {
                foreach (BsonValue elem in arr)
                {
                    if (ValuesEqual(elem, target))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool RegexMatch(string input, string pattern, string options)
    {
        RegexOptions rxOpts = RegexOptions.CultureInvariant;
        if (options.Contains('i')) rxOpts |= RegexOptions.IgnoreCase;
        if (options.Contains('m')) rxOpts |= RegexOptions.Multiline;
        if (options.Contains('s')) rxOpts |= RegexOptions.Singleline;
        return Regex.IsMatch(input, pattern, rxOpts);
    }

    private static bool MatchesBsonType(BsonValue val, BsonValue typeArg)
    {
        if (typeArg.IsNumeric)
            return (int)val.BsonType == typeArg.ToInt32();
        string name = typeArg.ToString() ?? string.Empty;
        return name switch
        {
            "double" => val.BsonType == BsonType.Double,
            "string" => val.BsonType == BsonType.String,
            "object" => val.BsonType == BsonType.Document,
            "array" => val.BsonType == BsonType.Array,
            "objectId" => val.BsonType == BsonType.ObjectId,
            "bool" => val.BsonType == BsonType.Boolean,
            "date" => val.BsonType == BsonType.DateTime,
            "null" => val.BsonType == BsonType.Null,
            "int" => val.BsonType == BsonType.Int32,
            "long" => val.BsonType == BsonType.Int64,
            "number" => val.IsNumeric,
            _ => false
        };
    }

    internal static List<BsonValue> ResolveFieldValues(BsonDocument doc, string path, out bool pathExisted)
    {
        string[] parts = path.Split('.');
        List<BsonValue> current = [doc];
        for (int i = 0; i < parts.Length; i++)
        {
            string seg = parts[i];
            List<BsonValue> next = new();
            bool isNumericIndex = int.TryParse(seg, out int arrIdx) && arrIdx >= 0;

            foreach (BsonValue item in current)
            {
                if (item is BsonDocument d)
                {
                    if (d.TryGetValue(seg, out BsonValue? found))
                        next.Add(found);
                }
                else if (item is BsonArray arr)
                {
                    if (isNumericIndex)
                    {
                        if (arrIdx < arr.Count)
                            next.Add(arr[arrIdx]);
                    }
                    else
                    {
                        foreach (BsonValue elem in arr)
                        {
                            if (elem is BsonDocument elemDoc && elemDoc.TryGetValue(seg, out BsonValue? found))
                                next.Add(found);
                        }
                    }
                }
            }

            if (next.Count == 0)
            {
                pathExisted = false;
                return [];
            }
            current = next;
        }
        pathExisted = current.Count > 0;
        return current;
    }

    internal static bool ValuesEqual(BsonValue a, BsonValue b)
    {
        if (a.IsBsonNull && b.IsBsonNull)
            return true;
        if (a.IsNumeric && b.IsNumeric)
            return CompareNumeric(a, b) == 0;
        if (a is BsonArray aa && b is BsonArray ba)
        {
            if (aa.Count != ba.Count) return false;
            for (int i = 0; i < aa.Count; i++)
                if (!ValuesEqual(aa[i], ba[i])) return false;
            return true;
        }
        if (a is BsonDocument ad && b is BsonDocument bd)
        {
            if (ad.ElementCount != bd.ElementCount) return false;
            foreach (BsonElement el in ad)
            {
                if (!bd.TryGetValue(el.Name, out BsonValue? bv) || !ValuesEqual(el.Value, bv))
                    return false;
            }
            return true;
        }
        return a.Equals(b);
    }

    private static bool TryCompareSameCategory(BsonValue a, BsonValue b, out int cmp)
    {
        cmp = 0;
        if (a.IsBsonNull || b.IsBsonNull)
            return false;
        if (a.IsNumeric && b.IsNumeric)
        {
            cmp = CompareNumeric(a, b);
            return true;
        }
        if (a.BsonType != b.BsonType)
            return false;
        cmp = a.CompareTo(b);
        return true;
    }

    private static int CompareNumeric(BsonValue a, BsonValue b)
    {
        if (a.BsonType == BsonType.Int64 && b.BsonType == BsonType.Int64)
            return a.AsInt64.CompareTo(b.AsInt64);
        if (a.BsonType == BsonType.Int32 && b.BsonType == BsonType.Int32)
            return a.AsInt32.CompareTo(b.AsInt32);
        if ((a.BsonType is BsonType.Int32 or BsonType.Int64) && (b.BsonType is BsonType.Int32 or BsonType.Int64))
            return a.ToInt64().CompareTo(b.ToInt64());
        return a.ToDouble().CompareTo(b.ToDouble());
    }

    internal static int CompareDocs(BsonDocument a, BsonDocument b, BsonDocument? sortSpec)
    {
        if (sortSpec is null || sortSpec.ElementCount == 0)
            return 0;

        foreach (BsonElement sortEl in sortSpec)
        {
            int dir = sortEl.Value.ToInt32() < 0 ? -1 : 1;
            BsonValue av = GetSortValue(a, sortEl.Name, dir);
            BsonValue bv = GetSortValue(b, sortEl.Name, dir);
            int cmp = CompareBsonOrder(av, bv);
            if (cmp != 0)
                return cmp * dir;
        }
        return 0;
    }

    private static BsonValue GetSortValue(BsonDocument doc, string path, int dir)
    {
        List<BsonValue> vals = ResolveFieldValues(doc, path, out bool existed);
        if (!existed || vals.Count == 0)
            return BsonNull.Value;
        BsonValue best = vals[0];
        if (best is BsonArray arr)
        {
            if (arr.Count == 0) return BsonNull.Value;
            best = arr[0];
            for (int i = 1; i < arr.Count; i++)
            {
                int c = CompareBsonOrder(arr[i], best);
                if (dir > 0 ? c < 0 : c > 0) best = arr[i];
            }
        }
        return best;
    }

    internal static int CompareBsonOrder(BsonValue a, BsonValue b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a.IsNumeric && b.IsNumeric) return CompareNumeric(a, b);
        int ra = TypeOrder(a.BsonType);
        int rb = TypeOrder(b.BsonType);
        if (ra != rb) return ra.CompareTo(rb);
        return a.CompareTo(b);
    }

    private static int TypeOrder(BsonType t) => t switch
    {
        BsonType.MinKey => 0,
        BsonType.Null or BsonType.Undefined => 1,
        BsonType.Int32 or BsonType.Int64 or BsonType.Double or BsonType.Decimal128 => 2,
        BsonType.String => 3,
        BsonType.Document => 4,
        BsonType.Array => 5,
        BsonType.Binary => 6,
        BsonType.ObjectId => 7,
        BsonType.Boolean => 8,
        BsonType.DateTime => 9,
        BsonType.Timestamp => 10,
        BsonType.RegularExpression => 11,
        BsonType.MaxKey => 100,
        _ => 50
    };

    internal static void ApplyUpdate(BsonDocument doc, BsonDocument update, bool isInsert)
    {
        if (!update.Elements.Any(e => e.Name.StartsWith('$')))
        {
            BsonValue? existingId = doc.TryGetValue("_id", out BsonValue? idVal) ? idVal : null;
            doc.Clear();
            foreach (BsonElement el in update)
                doc[el.Name] = el.Value.DeepClone();
            if (!doc.Contains("_id") && existingId is not null)
                doc["_id"] = existingId;
            return;
        }

        foreach (BsonElement op in update)
        {
            if (op.Value is not BsonDocument fields)
                continue;

            switch (op.Name)
            {
                case "$set":
                    foreach (BsonElement f in fields)
                        SetField(doc, f.Name, f.Value.DeepClone());
                    break;

                case "$setOnInsert":
                    if (isInsert)
                    {
                        foreach (BsonElement f in fields)
                            SetField(doc, f.Name, f.Value.DeepClone());
                    }
                    break;

                case "$unset":
                    foreach (BsonElement f in fields)
                        UnsetField(doc, f.Name);
                    break;

                case "$inc":
                    foreach (BsonElement f in fields)
                        IncrementField(doc, f.Name, f.Value);
                    break;

                case "$max":
                    foreach (BsonElement f in fields)
                        MinMaxField(doc, f.Name, f.Value, isMax: true);
                    break;

                case "$min":
                    foreach (BsonElement f in fields)
                        MinMaxField(doc, f.Name, f.Value, isMax: false);
                    break;

                case "$currentDate":
                    foreach (BsonElement f in fields)
                        SetField(doc, f.Name, new BsonDateTime(DateTime.UtcNow));
                    break;

                case "$push":
                    foreach (BsonElement f in fields)
                        PushField(doc, f.Name, f.Value);
                    break;

                case "$addToSet":
                    foreach (BsonElement f in fields)
                        AddToSetField(doc, f.Name, f.Value);
                    break;

                case "$pull":
                    foreach (BsonElement f in fields)
                        PullField(doc, f.Name, f.Value);
                    break;

                case "$pullAll":
                    foreach (BsonElement f in fields)
                    {
                        if (f.Value is BsonArray remArr)
                            PullAllField(doc, f.Name, remArr);
                    }
                    break;

                case "$pop":
                    foreach (BsonElement f in fields)
                        PopField(doc, f.Name, f.Value.ToInt32());
                    break;
            }
        }
    }

    private static BsonDocument? EnsureParentDocument(BsonDocument root, string[] parts, bool createMissing)
    {
        BsonDocument cur = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string seg = parts[i];
            if (!cur.TryGetValue(seg, out BsonValue? child) || child is not BsonDocument childDoc)
            {
                if (!createMissing)
                    return null;
                childDoc = new BsonDocument();
                cur[seg] = childDoc;
            }
            cur = childDoc;
        }
        return cur;
    }

    private static void SetField(BsonDocument doc, string path, BsonValue value)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: true);
        if (parent is not null)
            parent[parts[^1]] = value;
    }

    private static void UnsetField(BsonDocument doc, string path)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: false);
        parent?.Remove(parts[^1]);
    }

    private static void IncrementField(BsonDocument doc, string path, BsonValue delta)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: true);
        if (parent is null) return;
        string key = parts[^1];
        if (!parent.TryGetValue(key, out BsonValue? existing) || existing.IsBsonNull)
        {
            parent[key] = delta.DeepClone();
            return;
        }

        if (existing.BsonType == BsonType.Int64 || delta.BsonType == BsonType.Int64)
            parent[key] = BsonValue.Create(existing.ToInt64() + delta.ToInt64());
        else if (existing.BsonType == BsonType.Int32 && delta.BsonType == BsonType.Int32)
            parent[key] = BsonValue.Create(existing.AsInt32 + delta.AsInt32);
        else
            parent[key] = BsonValue.Create(existing.ToDouble() + delta.ToDouble());
    }

    private static void MinMaxField(BsonDocument doc, string path, BsonValue candidate, bool isMax)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: true);
        if (parent is null) return;
        string key = parts[^1];
        if (!parent.TryGetValue(key, out BsonValue? existing) || existing.IsBsonNull)
        {
            parent[key] = candidate.DeepClone();
            return;
        }

        int cmp = CompareBsonOrder(candidate, existing);
        if ((isMax && cmp > 0) || (!isMax && cmp < 0))
            parent[key] = candidate.DeepClone();
    }

    private static BsonArray EnsureArray(BsonDocument doc, string path)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: true);
        string key = parts[^1];
        if (!parent!.TryGetValue(key, out BsonValue? val) || val is not BsonArray arr)
        {
            arr = new BsonArray();
            parent[key] = arr;
        }
        return arr;
    }

    private static void PushField(BsonDocument doc, string path, BsonValue spec)
    {
        BsonArray arr = EnsureArray(doc, path);
        if (spec is BsonDocument modDoc && modDoc.Contains("$each"))
        {
            if (modDoc["$each"] is BsonArray eachArr)
            {
                foreach (BsonValue item in eachArr)
                    arr.Add(item.DeepClone());
            }
            if (modDoc.TryGetValue("$sort", out BsonValue? sortVal))
            {
                List<BsonValue> items = arr.ToList();
                items.Sort((a, b) =>
                {
                    if (sortVal is BsonDocument sortDoc && a is BsonDocument ad && b is BsonDocument bd)
                        return CompareDocs(ad, bd, sortDoc);
                    return CompareBsonOrder(a, b) * (sortVal.ToInt32() < 0 ? -1 : 1);
                });
                arr.Clear();
                foreach (BsonValue item in items)
                    arr.Add(item);
            }
            if (modDoc.TryGetValue("$slice", out BsonValue? sliceVal))
            {
                int slice = sliceVal.ToInt32();
                if (slice == 0)
                    arr.Clear();
                else if (slice > 0 && arr.Count > slice)
                {
                    List<BsonValue> keep = arr.Take(slice).ToList();
                    arr.Clear();
                    foreach (BsonValue item in keep) arr.Add(item);
                }
                else if (slice < 0 && arr.Count > -slice)
                {
                    List<BsonValue> keep = arr.Skip(arr.Count + slice).ToList();
                    arr.Clear();
                    foreach (BsonValue item in keep) arr.Add(item);
                }
            }
        }
        else
        {
            arr.Add(spec.DeepClone());
        }
    }

    private static void AddToSetField(BsonDocument doc, string path, BsonValue spec)
    {
        BsonArray arr = EnsureArray(doc, path);
        if (spec is BsonDocument modDoc && modDoc.TryGetValue("$each", out BsonValue? eachVal) && eachVal is BsonArray eachArr)
        {
            foreach (BsonValue item in eachArr)
            {
                if (!arr.Any(existing => ValuesEqual(existing, item)))
                    arr.Add(item.DeepClone());
            }
        }
        else if (!arr.Any(existing => ValuesEqual(existing, spec)))
        {
            arr.Add(spec.DeepClone());
        }
    }

    private static void PullField(BsonDocument doc, string path, BsonValue condition)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: false);
        if (parent is null || !parent.TryGetValue(parts[^1], out BsonValue? val) || val is not BsonArray arr)
            return;

        for (int i = arr.Count - 1; i >= 0; i--)
        {
            BsonValue item = arr[i];
            bool remove = condition switch
            {
                BsonDocument condDoc when item is BsonDocument itemDoc && !condDoc.Elements.Any(e => e.Name.StartsWith('$'))
                    => Matches(itemDoc, condDoc),
                BsonDocument condDoc when item is BsonDocument itemDoc
                    => Matches(itemDoc, condDoc),
                BsonDocument condDoc
                    => MatchesScalarOperators(item, condDoc),
                _ => ValuesEqual(item, condition)
            };
            if (remove)
                arr.RemoveAt(i);
        }
    }

    private static void PullAllField(BsonDocument doc, string path, BsonArray targets)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: false);
        if (parent is null || !parent.TryGetValue(parts[^1], out BsonValue? val) || val is not BsonArray arr)
            return;

        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (targets.Any(t => ValuesEqual(arr[i], t)))
                arr.RemoveAt(i);
        }
    }

    private static void PopField(BsonDocument doc, string path, int direction)
    {
        string[] parts = path.Split('.');
        BsonDocument? parent = EnsureParentDocument(doc, parts, createMissing: false);
        if (parent is null || !parent.TryGetValue(parts[^1], out BsonValue? val) || val is not BsonArray arr || arr.Count == 0)
            return;
        if (direction < 0)
            arr.RemoveAt(0);
        else
            arr.RemoveAt(arr.Count - 1);
    }

    internal static BsonDocument ApplyProjection(BsonDocument doc, BsonDocument? proj)
    {
        if (proj is null || proj.ElementCount == 0)
            return (BsonDocument)doc.DeepClone();

        bool includeId = !proj.TryGetValue("_id", out BsonValue? idSpec) || idSpec.ToBoolean();
        bool hasInclusion = proj.Elements.Any(e => e.Name != "_id" && e.Value.ToBoolean());
        BsonDocument result = new();

        if (hasInclusion)
        {
            if (includeId && doc.TryGetValue("_id", out BsonValue? idVal))
                result["_id"] = idVal.DeepClone();
            foreach (BsonElement el in proj)
            {
                if (el.Name == "_id" || !el.Value.ToBoolean()) continue;
                List<BsonValue> vals = ResolveFieldValues(doc, el.Name, out bool existed);
                if (existed && vals.Count > 0)
                    SetField(result, el.Name, vals[0].DeepClone());
            }
            return result;
        }

        result = (BsonDocument)doc.DeepClone();
        foreach (BsonElement el in proj)
        {
            if (!el.Value.ToBoolean())
                UnsetField(result, el.Name);
        }
        return result;
    }

    internal static List<BsonDocument> ExtractIndexKeys(BsonDocument doc, BsonDocument keySpec)
    {
        List<BsonDocument> keys = [new BsonDocument()];
        foreach (BsonElement el in keySpec)
        {
            List<BsonValue> vals = ResolveFieldValues(doc, el.Name, out bool existed);
            if (!existed || vals.Count == 0)
            {
                foreach (BsonDocument k in keys)
                    k[el.Name] = BsonNull.Value;
                continue;
            }

            List<BsonValue> expanded = new();
            foreach (BsonValue v in vals)
            {
                if (v is BsonArray arr)
                {
                    if (arr.Count == 0)
                        expanded.Add(BsonUndefined.Value);
                    else
                        expanded.AddRange(arr);
                }
                else
                {
                    expanded.Add(v);
                }
            }

            List<BsonDocument> nextKeys = new(keys.Count * Math.Max(1, expanded.Count));
            foreach (BsonDocument k in keys)
            {
                foreach (BsonValue val in expanded)
                {
                    BsonDocument copy = (BsonDocument)k.DeepClone();
                    copy[el.Name] = val.IsBsonUndefined ? BsonNull.Value : val.DeepClone();
                    nextKeys.Add(copy);
                }
            }
            keys = nextKeys;
        }
        return keys;
    }
}
