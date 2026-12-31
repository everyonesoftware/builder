namespace Builder.Extensions.Api;

/// <summary>An extension can't serve what it was given. The message is written for the user.</summary>
public class ExtensionRejectedException(string message) : IOException(message);
