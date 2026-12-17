namespace Retail.Register;

public sealed class UnsupportedStockCacheSchemaException(long version)
    : IOException($"Версия кассовой базы ({version}) не поддерживается этой версией приложения. База не изменена.")
{
    public long Version { get; } = version;
}
