namespace Builder.Windows.Extensions;

internal sealed record ElementDocumentation(string Name, string Description, Uri? Link, MsBuildPropertySource[]? Sources = null,
    string? Project = null, string LinkLabel = "Microsoft Learn documentation", string? Signature = null);
internal readonly record struct DocumentationSpan(int Start, int Length, ElementDocumentation Documentation);

// Summaries paraphrase the linked Microsoft Learn schema and task reference articles.
internal static partial class MsBuildDocumentation
{
    private const string Learn = "https://learn.microsoft.com/en-us/visualstudio/msbuild/";
    private const string SdkReference = "https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props#";

    private static readonly Dictionary<(string Role, string Name), string> SdkElements = new()
    {
        [("Property", "TargetFramework")] = "Selects the target framework for a .NET SDK project using a framework moniker such as net10.0.",
        [("Property", "TargetFrameworks")] = "Builds a .NET SDK project for each framework in a semicolon-separated list of framework monikers.",
        [("Property", "RuntimeIdentifier")] = "Selects a runtime platform, such as win-x64, for .NET SDK build or publish operations.",
        [("Property", "RuntimeIdentifiers")] = "Lists the runtime identifiers the .NET SDK should prepare assets for during restore.",
        [("Property", "SelfContained")] = "Controls whether .NET SDK output includes the runtime rather than requiring an installed runtime.",
        [("Property", "ImplicitUsings")] = "Controls whether the .NET SDK generates global using directives for a C# project.",
        [("Property", "GenerateAssemblyInfo")] = "Controls whether the .NET SDK generates assembly attributes from project properties.",
        [("Property", "GenerateDocumentationFile")] = "Controls whether the .NET SDK build generates XML documentation from source comments.",
        [("Property", "EnableDefaultItems")] = "Controls whether the .NET SDK automatically includes default items such as source files and resources.",
        [("Property", "ManagePackageVersionsCentrally")] = "Enables NuGet central package management, which lets projects share version declarations.",
        [("Item", "PackageReference")] = "Declares a NuGet package dependency for the project.",
        [("Item", "FrameworkReference")] = "Declares a reference to a shared .NET framework such as Microsoft.AspNetCore.App.",
        [("Item", "Using")] = "Asks the .NET SDK to generate a global using directive for a C# namespace, alias, or static type.",
        [("Item", "InternalsVisibleTo")] = "Asks the .NET SDK to grant another assembly access to this assembly's internal members.",
    };

    private static readonly Dictionary<string, (string Page, string Description)> Elements = new(StringComparer.Ordinal)
    {
        ["Project"] = ("project-element-msbuild", "The root of an MSBuild project file. It can select an SDK and specify the default and initial targets."),
        ["Sdk"] = ("sdk-element-msbuild", "References an MSBuild project SDK by name, optionally with a version, so its props and targets are imported."),
        ["Import"] = ("import-element-msbuild", "Includes the contents of another project file at this location."),
        ["ImportGroup"] = ("importgroup-element", "Groups imports so a condition can control whether they are included together."),
        ["PropertyGroup"] = ("propertygroup-element-msbuild", "Groups property assignments. A condition on the group applies to all of them."),
        ["Property"] = ("property-element-msbuild", "Assigns a value to the property named by the element. Reference it with $(PropertyName)."),
        ["ItemGroup"] = ("itemgroup-element-msbuild", "Groups declarations that add, update, or remove items from named lists."),
        ["Item"] = ("item-element-msbuild", "Adds, updates, or removes entries in the item list named by this element. Reference the list with @(ItemName)."),
        ["ItemDefinitionGroup"] = ("itemdefinitiongroup-element-msbuild", "Declares default metadata for item types. Individual items can override those defaults."),
        ["ItemDefinition"] = ("itemdefinitiongroup-element-msbuild", "Declares default metadata for the item type named by this element."),
        ["ItemMetadata"] = ("itemmetadata-element-msbuild", "Sets a named metadata value for an item. Reference item metadata with %(MetadataName)."),
        ["Choose"] = ("choose-element-msbuild", "Evaluates When clauses in order and uses the first match, or Otherwise if none matches."),
        ["When"] = ("when-element-msbuild", "Defines a conditional branch in Choose. Its contents are used only if its condition is the first one that evaluates to true."),
        ["Otherwise"] = ("otherwise-element-msbuild", "Provides the fallback branch of Choose when none of its When conditions matches."),
        ["Target"] = ("target-element-msbuild", "Groups build steps under a name. A target can declare dependencies and inputs and outputs for incremental builds."),
        ["Task"] = ("task-element-msbuild", "Invokes the build task named by this element. Its attributes supply parameters and its Output children capture results."),
        ["Output"] = ("output-element-msbuild", "Copies a task output parameter into an MSBuild property or item list."),
        ["OnError"] = ("onerror-element-msbuild", "Names targets to run if a task fails and stops the enclosing target."),
        ["UsingTask"] = ("usingtask-element-msbuild", "Tells MSBuild how to load or create the implementation of a named task."),
        ["ParameterGroup"] = ("parametergroup-element", "Declares the inputs and outputs of an inline task."),
        ["Parameter"] = ("parameter-element", "Declares a named inline-task parameter, including its type and whether it is required or an output."),
        ["TaskBody"] = ("taskbody-element-msbuild", "Supplies data or code to the task factory of a UsingTask declaration."),
        ["ProjectExtensions"] = ("projectextensions-element-msbuild", "Stores data for tools such as Visual Studio. MSBuild ignores its contents."),
    };

    // The named tasks in Microsoft's MSBuild and Visual C++ task references. SDK and custom tasks
    // without an entry fall back to the Task schema, not a guessed article URL.
    private static readonly Dictionary<string, (string Page, string Description)> Tasks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AL"] = ("al-assembly-linker-task", "Links modules and resource files into an assembly using the Assembly Linker."),
        ["AspNetCompiler"] = ("aspnetcompiler-task", "Precompiles an ASP.NET application with aspnet_compiler.exe."),
        ["AssignCulture"] = ("assignculture-task", "Detects culture names in item filenames and groups files by whether they specify a culture."),
        ["AssignProjectConfiguration"] = ("assignprojectconfiguration-task", "Matches project references to configurations and platforms from a solution configuration."),
        ["AssignTargetPath"] = ("assigntargetpath-task", "Assigns a destination-relative TargetPath to files in an item list."),
        ["CallTarget"] = ("calltarget-task", "Runs one or more named targets from the current project."),
        ["CombinePath"] = ("combinepath-task", "Combines a base path with each supplied path."),
        ["ConvertToAbsolutePath"] = ("converttoabsolutepath-task", "Converts a list of relative paths into absolute paths."),
        ["Copy"] = ("copy-task", "Copies files to a destination directory or to individually specified destinations."),
        ["CreateCSharpManifestResourceName"] = ("createcsharpmanifestresourcename-task", "Calculates manifest resource names using C# naming rules."),
        ["CreateItem"] = ("createitem-task", "Creates an item list from inputs and can add metadata to those items."),
        ["CreateProperty"] = ("createproperty-task", "Returns a supplied value for use as a build property."),
        ["CreateVisualBasicManifestResourceName"] = ("createvisualbasicmanifestresourcename-task", "Calculates manifest resource names using Visual Basic naming rules."),
        ["Csc"] = ("csc-task", "Invokes the C# compiler."),
        ["Delete"] = ("delete-task", "Deletes specified files, not directories."),
        ["DownloadFile"] = ("downloadfile-task", "Downloads a file from a specified URL into a local directory."),
        ["Error"] = ("error-task", "Logs a build error and fails the task when it runs."),
        ["Exec"] = ("exec-task", "Runs a command through the operating system's command shell."),
        ["FindAppConfigFile"] = ("findappconfigfile-task", "Searches item lists for the application configuration file."),
        ["FindInList"] = ("findinlist-task", "Finds a matching item in a list of items."),
        ["FindUnderPath"] = ("findunderpath-task", "Separates items according to whether their paths fall under a specified directory."),
        ["FormatUrl"] = ("formaturl-task", "Converts a URL into its canonical form."),
        ["FormatVersion"] = ("formatversion-task", "Formats a version string, replacing a trailing wildcard with the supplied revision."),
        ["GenerateApplicationManifest"] = ("generateapplicationmanifest-task", "Creates a ClickOnce application manifest or a native assembly manifest."),
        ["GenerateBootstrapper"] = ("generatebootstrapper-task", "Creates a setup bootstrapper that installs an application and its prerequisites."),
        ["GenerateDeploymentManifest"] = ("generatedeploymentmanifest-task", "Produces a ClickOnce deployment manifest."),
        ["GenerateResource"] = ("generateresource-task", "Converts between resource formats, including .resx and binary .resources files."),
        ["GenerateTrustInfo"] = ("generatetrustinfo-task", "Generates the trust information used in an application manifest."),
        ["GetAssemblyIdentity"] = ("getassemblyidentity-task", "Reads assembly identity information from assembly files."),
        ["GetFileHash"] = ("getfilehash-task", "Calculates a cryptographic hash for each input file."),
        ["GetFrameworkPath"] = ("getframeworkpath-task", "Returns a path to the installed .NET Framework."),
        ["GetFrameworkSdkPath"] = ("getframeworksdkpath-task", "Finds a location for the installed .NET Framework SDK."),
        ["GetReferenceAssemblyPaths"] = ("getreferenceassemblypaths-task", "Finds reference assembly directories for a target framework."),
        ["LC"] = ("lc-task", "Invokes the License Compiler to generate a binary .licenses file."),
        ["MakeDir"] = ("makedir-task", "Creates the specified directories, including missing parents."),
        ["Message"] = ("message-task", "Writes a message to the build log at the specified importance."),
        ["Move"] = ("move-task", "Moves files to a destination directory or to individually specified destinations."),
        ["MSBuild"] = ("msbuild-task", "Builds the requested targets in specified MSBuild projects."),
        ["ReadLinesFromFile"] = ("readlinesfromfile-task", "Reads lines from a text file into an item list."),
        ["RegisterAssembly"] = ("registerassembly-task", "Registers a managed assembly for COM interoperation."),
        ["RemoveDir"] = ("removedir-task", "Removes directories and their contents."),
        ["RemoveDuplicates"] = ("removeduplicates-task", "Returns an item list with duplicate entries removed."),
        ["RequiresFramework35SP1Assembly"] = ("requiresframework35sp1assembly-task", "Checks whether deployment inputs require .NET Framework 3.5 SP1."),
        ["ResolveAssemblyReference"] = ("resolveassemblyreference-task", "Resolves assembly references to files and discovers their dependencies."),
        ["ResolveComReference"] = ("resolvecomreference-task", "Resolves COM type libraries and locates or generates their managed wrappers."),
        ["ResolveKeySource"] = ("resolvekeysource-task", "Locates the strong-name key or certificate used for signing."),
        ["ResolveManifestFiles"] = ("resolvemanifestfiles-task", "Collects and categorizes files for manifest generation."),
        ["ResolveNativeReference"] = ("resolvenativereference-task", "Resolves native manifest references and their dependencies."),
        ["ResolveNonMSBuildProjectOutput"] = ("resolvenonmsbuildprojectoutput-task", "Determines the output files for project references that are not MSBuild projects."),
        ["SGen"] = ("sgen-task", "Generates an XML serialization assembly for types in a .NET Framework assembly."),
        ["SignFile"] = ("signfile-task", "Authenticode-signs a file using a specified certificate."),
        ["Touch"] = ("touch-task", "Sets file timestamps, optionally creating missing files."),
        ["UnregisterAssembly"] = ("unregisterassembly-task", "Removes COM registration for managed assemblies."),
        ["Unzip"] = ("unzip-task", "Extracts ZIP archive contents into a destination directory."),
        ["UpdateManifest"] = ("updatemanifest-task", "Updates selected fields in an existing manifest."),
        ["Vbc"] = ("vbc-task", "Invokes the Visual Basic compiler."),
        ["VerifyFileHash"] = ("verifyfilehash-task", "Checks that a file's calculated hash matches an expected value."),
        ["Warning"] = ("warning-task", "Writes a warning to the build log without failing the task."),
        ["WriteCodeFragment"] = ("writecodefragment-task", "Generates source code containing assembly-level attributes."),
        ["WriteLinesToFile"] = ("writelinestofile-task", "Writes a list of lines to a text file, appending or replacing its contents."),
        ["XmlPeek"] = ("xmlpeek-task", "Reads values selected by an XPath query from XML."),
        ["XmlPoke"] = ("xmlpoke-task", "Changes values selected by an XPath query in an XML file."),
        ["XslTransformation"] = ("xsltransformation-task", "Applies an XSLT stylesheet to XML input."),
        ["ZipDirectory"] = ("zipdirectory-task", "Compresses a directory into a ZIP archive."),
        ["ResGen"] = ("generateresource-task", "This resource-generation task is obsolete. Microsoft Learn recommends GenerateResource instead."),
        // Visual C++ workload tasks.
        ["BscMake"] = ("bscmake-task", "Builds a browse information file from compiler outputs. The Visual Studio IDE no longer uses this tool."),
        ["CL"] = ("cl-task", "Invokes Microsoft's C++ compiler, cl.exe."),
        ["CPPClean"] = ("cppclean-task", "Removes temporary files created when building a C++ project."),
        ["ClangCompile"] = ("clangcompile-task", "Invokes the Clang C++ compiler."),
        ["CustomBuild"] = ("custombuild-task", "Runs custom C++ build commands through cmd.exe. Declare file dependencies explicitly for incremental builds."),
        ["FXC"] = ("fxc-task", "Compiles HLSL shaders as part of the build."),
        ["GetOutOfDateItems"] = ("getoutofdateitems-task", "Uses tracking logs to identify inputs that need rebuilding and updates the logs."),
        ["GetOutputFileName"] = ("getoutputfilename-task", "Determines the output filename for tools that accept either a directory or a full output path."),
        ["LIB"] = ("lib-task", "Invokes the Microsoft Library Manager to create or manage COFF libraries and related files."),
        ["Link"] = ("link-task", "Invokes the Microsoft C++ linker to produce an executable or DLL from object files and libraries."),
        ["MIDL"] = ("midl-task", "Invokes the Microsoft Interface Definition Language compiler."),
        ["MT"] = ("mt-task", "Invokes the Microsoft Manifest Tool, mt.exe."),
        ["MultiToolTask"] = ("multitooltask-task", "Experimental task that can run MIDL, CL, Clang, and FXC work in parallel."),
        ["ParallelCustomBuild"] = ("parallelcustombuild-task", "Runs multiple instances of CustomBuild concurrently."),
        ["RC"] = ("rc-task", "Invokes the Windows Resource Compiler to produce a .res file."),
        ["SetEnv"] = ("setenv-task", "Sets or removes an environment variable during the build."),
        ["VCMessage"] = ("vcmessage-task", "Writes C++ build warnings and errors to the build log."),
        ["XDCMake"] = ("xdcmake-task", "Merges .xdc documentation files into an XML documentation file."),
        ["XSD"] = ("xsd-task", "Invokes the XML Schema Definition tool to generate schemas or class files."),
    };

    internal static ElementDocumentation DescribeReference(string name, MsBuildPropertyTrace? trace)
    {
        var known = name.ToUpperInvariant() switch
        {
            "NUGETPACKAGEROOT" => new(name, "Root of the NuGet global packages folder.",
                new Uri("https://learn.microsoft.com/en-us/nuget/consume-packages/managing-the-global-packages-and-cache-folders")),
            "CONFIGURATION" => new(name, "Build configuration, such as Debug or Release.",
                new Uri(Learn + "common-msbuild-project-properties")),
            "MSBUILDTHISFILEDIRECTORY" => new(name, "Directory of the file containing this reference, including the trailing separator.",
                new Uri(Learn + "msbuild-reserved-and-well-known-properties")),
            "MSBUILDPROJECTDIRECTORY" => new(name, "Directory of the top-level project, without a trailing separator.",
                new Uri(Learn + "msbuild-reserved-and-well-known-properties")),
            _ => Find("Property", name, false),
        };
        var sources = trace?.Sources.TryGetValue(name, out var matches) == true ? matches : null;
        var status = sources?.Count switch
        {
            null or 0 => "No assignment found in the files traced.",
            1 => "One assignment found. MSBuild was not evaluated.",
            var count => $"{count} assignments found. MSBuild was not evaluated.",
        };
        if (sources?.Count > 6) status += " Showing the first six.";
        if (trace?.Note is { } note) status += " " + note;
        return new($"$({name})", known.Description + "\n" + status, known.Link,
            sources?.Take(6).ToArray(), trace?.Project);
    }

    internal static ElementDocumentation Find(string role, string name, bool locallyDeclaredTask)
    {
        if (SdkElements.TryGetValue((role, name), out var summary))
            return new(name, summary, new Uri(SdkReference + name.ToLowerInvariant()));
        var entry = role == "Task" && !locallyDeclaredTask && Tasks.TryGetValue(name, out var task) ? task : Elements[role];
        return new(name, entry.Description, new Uri(Learn + entry.Page));
    }
}
