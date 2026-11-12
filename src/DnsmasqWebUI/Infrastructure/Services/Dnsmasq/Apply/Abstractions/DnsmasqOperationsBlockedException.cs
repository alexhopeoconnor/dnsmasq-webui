namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;

/// <summary>A previous command has no safe completion boundary; reject the next transaction before writes.</summary>
public sealed class DnsmasqOperationsBlockedException(string message) : InvalidOperationException(message);
