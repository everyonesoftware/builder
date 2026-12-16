namespace Builder.Windows.Extensions;

internal readonly record struct SourceDiagnostic(int Start, int Length, string Message);
