namespace Builder.Windows.Extensions;

internal static partial class MsBuildDocumentation
{
    // Each summary is scoped to the owning element. The footer leads to the
    // Attributes or Parameters section of the corresponding Microsoft Learn article.
    internal static ElementDocumentation? FindAttribute(string role, string name, string attribute, bool locallyDeclaredTask)
    {
        var page = Elements[role].Page;
        var section = "#attributes";
        string? description = (role, attribute) switch
        {
            ("Project", "Sdk") => "Names the project SDK. MSBuild implicitly imports its props before the project body and its targets after it.",
            ("Project", "DefaultTargets") => "Lists the targets to run if none are requested explicitly.",
            ("Project", "InitialTargets") => "Lists targets to run before the requested or default targets.",
            ("Project", "ToolsVersion") => "Selects the toolset in older MSBuild projects. This attribute is obsolete in newer versions of MSBuild.",
            ("Project", "TreatAsLocalProperty") => "Lists properties that the project can override even when supplied as global properties.",
            ("Project", "xmlns") => "Declares the default XML namespace. Older projects use the MSBuild 2003 namespace; modern projects usually omit it.",
            ("Sdk", "Name") => "Names the SDK to resolve and import.",
            ("Sdk", "Version") => "Requests a particular version of the SDK.",
            ("Import", "Project") => "Identifies the project file to import. A relative path is resolved from the file containing this import.",
            ("Import", "Sdk") => "Names the SDK in which to look for the imported file.",
            ("Import" or "ItemGroup" or "Target", "Label") => "Gives the element an identifier for tools or readers; the label does not control build execution.",
            ("Import" or "ImportGroup" or "PropertyGroup" or "Property" or "ItemGroup" or "Item" or "ItemDefinitionGroup" or "ItemMetadata" or
                "When" or "Target" or "Task" or "Output" or "OnError" or "UsingTask", "Condition") =>
                "An MSBuild expression that must evaluate to true for this element to apply.",
            ("Item", "Include") => "Adds matching entries to the named item list. Accepts semicolon-separated entries and, for paths, wildcards.",
            ("Item", "Exclude") => "Filters entries from this Include operation without removing items previously added to the list.",
            ("Item", "Remove") => "Removes matching entries from the existing item list.",
            ("Item", "Update") => "Changes metadata on matching existing items without adding new items.",
            ("Item", "MatchOnMetadata") => "Matches items to remove using the named metadata values rather than their item identities.",
            ("Item", "MatchOnMetadataOptions") => "Controls how metadata values are compared when removing items with MatchOnMetadata.",
            ("Item", "KeepDuplicates") => "Controls whether an identical item can be added again by an item declaration inside a target.",
            ("Item", "KeepMetadata") => "Keeps only the listed metadata when adding items inside a target.",
            ("Item", "RemoveMetadata") => "Drops the listed metadata when adding items inside a target.",
            ("Target", "Name") => "Names the target so it can be requested or referenced by other targets.",
            ("Target", "Inputs") => "Files MSBuild compares with Outputs to decide whether this target needs to run.",
            ("Target", "Outputs") => "Files produced by the target that MSBuild checks when deciding whether it is up to date.",
            ("Target", "Returns") => "Items this target returns to callers of the target.",
            ("Target", "KeepDuplicateOutputs") => "Controls whether the target can return duplicate items.",
            ("Target", "BeforeTargets") => "Lists targets that this target should run before, if they are scheduled.",
            ("Target", "AfterTargets") => "Lists targets that this target should run after, if they are scheduled.",
            ("Target", "DependsOnTargets") => "Lists dependencies that must run before this target.",
            ("Task", "ContinueOnError") => "Controls whether a task failure stops the build or allows it to continue, and whether errors are treated as warnings.",
            ("Task", "MSBuildArchitecture") => "Requests the architecture used to run this task.",
            ("Task", "MSBuildRuntime") => "Requests the runtime used to run this task.",
            ("Output", "TaskParameter") => "Names the task output parameter to capture.",
            ("Output", "PropertyName") => "Names the build property that receives the task output. Use this or ItemName.",
            ("Output", "ItemName") => "Names the item list that receives the task output. Use this or PropertyName.",
            ("OnError", "ExecuteTargets") => "Lists targets to run when a task failure stops the enclosing target.",
            ("UsingTask", "TaskName") => "Names the task implemented by the assembly or task factory.",
            ("UsingTask", "AssemblyFile") => "Specifies the path to the assembly that implements the task.",
            ("UsingTask", "AssemblyName") => "Specifies the assembly identity to load, rather than an assembly file path.",
            ("UsingTask", "TaskFactory") => "Names the factory that creates the task implementation.",
            ("UsingTask", "Override") => "Gives this task registration precedence over registrations without Override.",
            ("UsingTask", "Runtime") => "Specifies which runtime the registered task can run under.",
            ("UsingTask", "Architecture") => "Specifies which process architecture the registered task can run under.",
            ("Parameter", "ParameterType") => "Specifies the .NET type of an inline task parameter.",
            ("Parameter", "Output") => "Marks the inline task parameter as an output that callers can capture.",
            ("Parameter", "Required") => "Indicates that callers must supply the inline task parameter.",
            ("TaskBody", "Evaluate") => "Controls whether MSBuild expands expressions in the task body before passing it to the factory.",
            _ => null,
        };

        if (description is null && role == "Task" && !locallyDeclaredTask && Tasks.TryGetValue(name, out var task))
        {
            description = TaskParameter(name.ToUpperInvariant(), attribute);
            page = task.Page;
            section = page is "calltarget-task" or "writelinestofile-task" ? "#task-parameters" : "#parameters";
        }
        var title = $"{name}.{attribute}";
        if (description is null && role == "Item" && name == "PackageReference")
        {
            description = attribute switch
            {
                "Version" => "Specifies the NuGet package version or version range requested by this project.",
                _ => null,
            };
            if (description is not null) return new(title, description, new Uri(SdkReference + "packagereference"));
        }

        return description is null ? null : new(title, description, new Uri(Learn + page + section));
    }

    private static string? TaskParameter(string task, string parameter) => (task, parameter) switch
    {
        ("MESSAGE", "Importance") => "Sets the message importance to high, normal, or low. Logger verbosity controls whether it is displayed.",
        ("MESSAGE" or "WARNING" or "ERROR", "Text") => "Sets the text written to the build log.",
        ("WARNING" or "ERROR", "Code") => "Sets the diagnostic code reported with the message.",
        ("WARNING" or "ERROR", "File") => "Associates the diagnostic with the specified file.",
        ("COPY" or "MOVE", "SourceFiles") => "Lists the files to copy or move.",
        ("COPY" or "MOVE", "DestinationFiles") => "Lists destination paths in the same order as SourceFiles, one path per input file.",
        ("COPY" or "MOVE", "DestinationFolder") => "Specifies a single output folder for all source files.",
        ("COPY", "SkipUnchangedFiles") => "Skips copies when both file size and last-modified time match.",
        ("COPY", "OverwriteReadOnlyFiles") => "Allows Copy to replace a read-only destination file.",
        ("EXEC", "Command") => "Specifies the command line or command lines to execute.",
        ("EXEC", "WorkingDirectory") => "Sets the directory from which the command is run.",
        ("EXEC", "IgnoreExitCode") => "Allows the task to succeed even if the command returns a nonzero exit code.",
        ("EXEC", "ConsoleToMSBuild") => "Captures standard output and standard error in the ConsoleOutput task output.",
        ("CALLTARGET", "Targets") => "Lists the targets to build in the current project.",
        ("MSBUILD", "Targets") => "Lists the targets to build. If omitted, the projects' default targets are used.",
        ("MSBUILD", "Projects") => "Lists the project files to build.",
        ("MSBUILD", "Properties") => "Passes property name/value pairs to the projects being built.",
        ("MSBUILD", "BuildInParallel") => "Allows projects in the Projects list to build in parallel when multiple MSBuild nodes are available.",
        ("DELETE", "Files") => "Lists the files to delete. To remove directories, use RemoveDir instead.",
        ("MAKEDIR" or "REMOVEDIR", "Directories") => "Lists the directories to create or remove.",
        ("READLINESFROMFILE" or "WRITELINESTOFILE", "File") => "Specifies the file to read from or write to.",
        ("WRITELINESTOFILE", "Lines") => "Supplies the lines to write to the file.",
        ("WRITELINESTOFILE", "Overwrite") => "Replaces the file contents instead of appending when true.",
        ("WRITELINESTOFILE", "WriteOnlyWhenDifferent") => "When overwriting, skips the write if the existing contents already match.",
        _ => null,
    };
}
