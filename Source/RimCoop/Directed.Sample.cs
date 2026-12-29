using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>Shows how an area of <see cref="Directed"/> is written.</summary>
internal static partial class Directed
{
    static void SamplePrepare()
    {
        Setup("bed", () => Build("Bed", "bed"));
        Setup("shelf", () => { Build("Shelf", "shelf one"); Build("Shelf", "shelf two"); });
        Setup("colonist", () => Mark(Put(Colonist()), "worker"));
        Setup("child", () =>
        {
            var baby = Mark(Put(Colonist(DevelopmentalStage.Child, age: 3)), "child");
            var letter = (ChoiceLetter_BabyToChild)LetterMaker.MakeLetter("grown up", "text", LetterDefOf.BabyToChild, baby); letter.Start(); Find.LetterStack.ReceiveLetter(letter); RimCoopMod.Say("letters: " + string.Join(" | ", Find.LetterStack.LettersListForReading.Select(l => l.Label)));
        });
    }

    static IEnumerable<Case> SampleCases()
    {
        yield return new("RimWorld.Building_Bed::<GetGizmos>b__54_3", () => Click(Marked<Building_Bed>("bed"), "medical"), () => Marked<Building_Bed>("bed").Medical);
        yield return new("RimWorld.CompAssignableToPawn_Bed::TryAssignPawn", () => { Click(Marked<Building_Bed>("bed"), "medical"); Marked<Building_Bed>("bed").CompAssignableToPawn.TryAssignPawn(Marked<Pawn>("worker")); }, () => Marked<Pawn>("worker").ownership.OwnedBed == Marked<Building_Bed>("bed"));
        yield return new("RimWorld.StorageSettings::set_Priority", () => Marked<Building_Storage>("shelf one").settings.Priority = StoragePriority.Critical, () => Marked<Building_Storage>("shelf one").settings.Priority == StoragePriority.Critical);
        yield return new("RimWorld.ChoiceLetter_BabyToChild::ChoseColonist", () => Answer("Grown up", "ChoseColonist"), () => !Find.LetterStack.LettersListForReading.Exists(l => l is ChoiceLetter_BabyToChild));
    }
}
