namespace WebhookInbox.Assinatura;

public sealed class OpcoesDeWebhook
{
    public const string Secao = "Webhooks";

    /// <summary>Diferença máxima entre o timestamp assinado e o relógio local.</summary>
    public int ToleranciaSegundos { get; set; } = 300;

    public int TamanhoMaximoBytes { get; set; } = 64 * 1024;

    public Dictionary<string, OpcoesDeFornecedor> Fornecedores { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan Tolerancia => TimeSpan.FromSeconds(ToleranciaSegundos);

    /// <summary>Falha na subida se algum fornecedor estiver sem segredo válido: melhor não subir do que aceitar tudo.</summary>
    public IEnumerable<string> Validar()
    {
        if (Fornecedores.Count == 0)
        {
            yield return "Nenhum fornecedor configurado em Webhooks:Fornecedores.";
        }

        foreach (var (nome, fornecedor) in Fornecedores)
        {
            if (fornecedor.Segredos.Count == 0)
            {
                yield return $"Fornecedor '{nome}' sem segredo. Defina Webhooks__Fornecedores__{nome}__Segredos__0 (veja o README).";
            }

            foreach (var segredo in fornecedor.Segredos)
            {
                var bytes = new byte[256];
                if (!Convert.TryFromBase64String(segredo, bytes, out var tamanho) || tamanho < 24)
                {
                    yield return $"Fornecedor '{nome}' tem segredo que não é base64 com ao menos 24 bytes.";
                }
            }
        }
    }
}

public sealed class OpcoesDeFornecedor
{
    /// <summary>Segredos em base64. O primeiro é o atual; os outros ficam aceitos durante a rotação.</summary>
    public List<string> Segredos { get; set; } = [];

    public IReadOnlyList<byte[]> SegredosEmBytes() => Segredos.Select(Convert.FromBase64String).ToList();
}

public sealed class ValidadorDeOpcoesDeWebhook : Microsoft.Extensions.Options.IValidateOptions<OpcoesDeWebhook>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, OpcoesDeWebhook options)
    {
        var problemas = options.Validar().ToList();
        return problemas.Count == 0
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
            : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problemas);
    }
}
