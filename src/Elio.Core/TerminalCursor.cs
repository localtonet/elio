namespace Elio.Core;

/// <summary>
/// The shape the terminal's cursor has while the program in it has not asked for one of its own. Saved as its
/// number, so the block has to stay first: a settings file from before there was a choice says nothing, and that
/// reads as the block every terminal had then. A number that is none of these is taken for the block as well.
/// </summary>
public enum TerminalCursor
{
    /// <summary>A filled cell, with the character under it shown in the background's color.</summary>
    Block,

    /// <summary>A thin line in front of the character.</summary>
    Bar,

    /// <summary>A line under the character.</summary>
    Underline,
}
