using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public enum PersonRelationKind
{
    ExtraNationality,
    TrainedInNation,
    TrainedAtClub,
    FavouredClub,
    DislikedClub,
    FavouredPerson,
    DislikedPerson,
}

public sealed record PersonRelationEntry(
    PersonRelationKind Kind,
    int Index,
    Entity? Target,
    nint RawTargetPtr,
    ushort Key,
    ushort Value,
    byte[] Tail)
{
    public string Label => Kind switch
    {
        PersonRelationKind.ExtraNationality => "Second / Extra Nationality",
        PersonRelationKind.TrainedInNation => "Trained in Nation",
        PersonRelationKind.TrainedAtClub => "Trained at Club",
        PersonRelationKind.FavouredClub => "Favoured Club",
        PersonRelationKind.DislikedClub => "Disliked Club",
        PersonRelationKind.FavouredPerson => "Favoured Personnel",
        PersonRelationKind.DislikedPerson => "Disliked Personnel",
        _ => Kind.ToString(),
    };

    public static ushort KeyFor(PersonRelationKind kind) => kind switch
    {
        PersonRelationKind.ExtraNationality => 0x0908,
        PersonRelationKind.TrainedInNation => 0x4608,
        PersonRelationKind.TrainedAtClub => 0x4801,
        PersonRelationKind.FavouredClub => 0x0301,
        PersonRelationKind.DislikedClub => 0x0401,
        PersonRelationKind.FavouredPerson => 0x0103,
        PersonRelationKind.DislikedPerson => 0x0203,
        _ => 0,
    };

    public static EntityKind TargetKindFor(PersonRelationKind kind) => kind switch
    {
        PersonRelationKind.ExtraNationality or PersonRelationKind.TrainedInNation => EntityKind.Nation,
        PersonRelationKind.TrainedAtClub or PersonRelationKind.FavouredClub or PersonRelationKind.DislikedClub => EntityKind.Club,
        _ => EntityKind.Player,
    };

    public static string DefaultTailFor(PersonRelationKind kind) => kind switch
    {
        PersonRelationKind.ExtraNationality => "645000FF",
        PersonRelationKind.TrainedInNation => "02FF00FF",
        PersonRelationKind.TrainedAtClub => "01FF00FF",
        PersonRelationKind.FavouredClub => "640000FF",
        PersonRelationKind.DislikedClub => "640000FF",
        PersonRelationKind.FavouredPerson => "640000FF",
        PersonRelationKind.DislikedPerson => "640000FF",
        _ => "000000FF",
    };

    public static PersonRelationKind? FromKey(ushort key) => key switch
    {
        0x0908 => PersonRelationKind.ExtraNationality,
        0x4608 => PersonRelationKind.TrainedInNation,
        0x4801 => PersonRelationKind.TrainedAtClub,
        0x0301 => PersonRelationKind.FavouredClub,
        0x0401 => PersonRelationKind.DislikedClub,
        0x0103 => PersonRelationKind.FavouredPerson,
        0x0203 => PersonRelationKind.DislikedPerson,
        _ => null,
    };
}

public sealed record PersonLanguageEntry(
    int Index,
    Entity? Language,
    nint EntryAddress,
    int Proficiency);
