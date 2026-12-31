namespace CloudAgent.Web;

/// <summary>A handover that another agent can go on with, for example one on your own machine.</summary>
public static class Summary
{
    /// <summary>The turn it starts is recognised by this text, so its answer can be downloaded.</summary>
    public const string Prompt = """
        Write a handover of this session for another agent that has not seen any of it. It has to be able to go on from your text alone.

        Use these headings:
        # <name of the task>
        ## Goal: what was asked for, with every requirement and wish that is still valid
        ## Done: what exists now, and how it was checked
        ## Decisions: what was decided and why, also what was tried and didn't work
        ## Open: what is left, in order, and what is not certain
        ## Files: every file that was created or changed, with its path and what it is for

        Be exact: names, paths, commands, versions and numbers. Name passwords and tokens only by the name of their variable. Answer with
        the handover only, as Markdown.
        """;
}
