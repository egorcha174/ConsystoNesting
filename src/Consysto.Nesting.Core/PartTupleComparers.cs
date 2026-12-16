using System.Runtime.CompilerServices;

namespace Consysto.Nesting.Core;

/// <summary>
/// Reference-identity equality comparers for tuple keys containing <see cref="PartDefinition"/>.
/// <see cref="PartDefinition"/> is a record, so default ValueTuple equality compares all fields by value
/// instead of object reference.
/// </summary>
public static class PartTupleComparers
{
    public static IEqualityComparer<PartDefinition> PartRef { get; } =
        new PartRefComparer();

    public static IEqualityComparer<(PartDefinition Part, long Angle100, bool Mirrored)> PartLongBool { get; } =
        new PartLongBoolComparer();

    public static IEqualityComparer<(PartDefinition Part, double Angle, bool Mirrored)> PartDoubleBool { get; } =
        new PartDoubleBoolComparer();

    public static IEqualityComparer<(PartDefinition Part, int Index)> PartInt { get; } =
        new PartIntComparer();

    public static IEqualityComparer<(PartDefinition Part, long Ang100, bool Mirrored, long Clear100)> PartLongBoolLong { get; } =
        new PartLongBoolLongComparer();

    public static IEqualityComparer<(PartDefinition Part, long Angle100, bool Mirrored, int Num, long Min10, long H10)> PartLabelKey { get; } =
        new PartLabelKeyComparer();

    private sealed class PartRefComparer : IEqualityComparer<PartDefinition>
    {
        public bool Equals(PartDefinition? x, PartDefinition? y) => ReferenceEquals(x, y);

        public int GetHashCode(PartDefinition obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private sealed class PartLongBoolComparer : IEqualityComparer<(PartDefinition Part, long Angle100, bool Mirrored)>
    {
        public bool Equals((PartDefinition Part, long Angle100, bool Mirrored) x, (PartDefinition Part, long Angle100, bool Mirrored) y) =>
            ReferenceEquals(x.Part, y.Part) && x.Angle100 == y.Angle100 && x.Mirrored == y.Mirrored;

        public int GetHashCode((PartDefinition Part, long Angle100, bool Mirrored) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Angle100, obj.Mirrored);
    }

    private sealed class PartDoubleBoolComparer : IEqualityComparer<(PartDefinition Part, double Angle, bool Mirrored)>
    {
        public bool Equals((PartDefinition Part, double Angle, bool Mirrored) x, (PartDefinition Part, double Angle, bool Mirrored) y) =>
            ReferenceEquals(x.Part, y.Part) &&
            EqualityComparer<double>.Default.Equals(x.Angle, y.Angle) &&
            x.Mirrored == y.Mirrored;

        public int GetHashCode((PartDefinition Part, double Angle, bool Mirrored) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Angle, obj.Mirrored);
    }

    private sealed class PartIntComparer : IEqualityComparer<(PartDefinition Part, int Index)>
    {
        public bool Equals((PartDefinition Part, int Index) x, (PartDefinition Part, int Index) y) =>
            ReferenceEquals(x.Part, y.Part) && x.Index == y.Index;

        public int GetHashCode((PartDefinition Part, int Index) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Index);
    }

    private sealed class PartLongBoolLongComparer : IEqualityComparer<(PartDefinition Part, long Ang100, bool Mirrored, long Clear100)>
    {
        public bool Equals((PartDefinition Part, long Ang100, bool Mirrored, long Clear100) x, (PartDefinition Part, long Ang100, bool Mirrored, long Clear100) y) =>
            ReferenceEquals(x.Part, y.Part) && x.Ang100 == y.Ang100 && x.Mirrored == y.Mirrored && x.Clear100 == y.Clear100;

        public int GetHashCode((PartDefinition Part, long Ang100, bool Mirrored, long Clear100) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Ang100, obj.Mirrored, obj.Clear100);
    }

    private sealed class PartLabelKeyComparer : IEqualityComparer<(PartDefinition Part, long Angle100, bool Mirrored, int Num, long Min10, long H10)>
    {
        public bool Equals((PartDefinition Part, long Angle100, bool Mirrored, int Num, long Min10, long H10) x, (PartDefinition Part, long Angle100, bool Mirrored, int Num, long Min10, long H10) y) =>
            ReferenceEquals(x.Part, y.Part) && x.Angle100 == y.Angle100 && x.Mirrored == y.Mirrored &&
            x.Num == y.Num && x.Min10 == y.Min10 && x.H10 == y.H10;

        public int GetHashCode((PartDefinition Part, long Angle100, bool Mirrored, int Num, long Min10, long H10) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Angle100, obj.Mirrored, obj.Num, obj.Min10, obj.H10);
    }
}
