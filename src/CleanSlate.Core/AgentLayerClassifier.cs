namespace CleanSlate.Core;

/// <summary>Classifies Agent cleanup layers that contain credentials or models.</summary>
public static class AgentLayerClassifier
{
    public static bool IsCredentialOrModel(string? layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return false;
        }

        var name = layerName.Trim();
        return name.StartsWith("L4", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("L5", StringComparison.OrdinalIgnoreCase)
            || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || name.Contains("model", StringComparison.OrdinalIgnoreCase)
            || name.Contains("token", StringComparison.OrdinalIgnoreCase)
            || name.Contains("secret", StringComparison.OrdinalIgnoreCase);
    }
}