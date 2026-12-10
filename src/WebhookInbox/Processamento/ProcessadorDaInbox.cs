using WebhookInbox.Inbox;

namespace WebhookInbox.Processamento;

/// <summary>
/// Tira um item da inbox e entrega ao manipulador. Falha reagenda com espera exponencial;
/// depois de <see cref="MaximoDeTentativas"/> o item vai para Morto e para de ser tentado.
/// </summary>
public sealed class ProcessadorDaInbox(
    ArmazemDaInbox armazem, IEnumerable<IManipuladorDeEvento> manipuladores, TimeProvider relogio, ILogger<ProcessadorDaInbox> log)
{
    public const int MaximoDeTentativas = 5;
    public static readonly TimeSpan Prazo = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan EsperaBase = TimeSpan.FromSeconds(10);

    /// <summary>Espera antes da próxima tentativa: 10 s, 20 s, 40 s, 80 s.</summary>
    public static TimeSpan Espera(int tentativasFeitas) => EsperaBase * Math.Pow(2, tentativasFeitas);

    /// <summary>Processa um item. Devolve false quando não há nada pronto.</summary>
    public async Task<bool> ProcessarProximoAsync(CancellationToken ct = default)
    {
        var item = await armazem.ReservarProximoAsync(Prazo, ct);
        if (item is null)
        {
            return false;
        }

        var manipulador = manipuladores.FirstOrDefault(m => m.Atende(item.Tipo));
        if (manipulador is null)
        {
            // Tipo que não interessa: confirma para o remetente não reenviar e segue.
            log.LogInformation("Evento {EventoId} do tipo {Tipo} sem manipulador; ignorado.", item.EventoId, item.Tipo);
            await armazem.ConcluirAsync(item.Id, ct);
            return true;
        }

        try
        {
            await manipulador.ProcessarAsync(item, ct);
            await armazem.ConcluirAsync(item.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var erro = $"{ex.GetType().Name}: {ex.Message}";
            if (item.Tentativas + 1 >= MaximoDeTentativas)
            {
                log.LogError(ex, "Evento {EventoId} falhou {Tentativas} vezes; marcado como morto.", item.EventoId, item.Tentativas + 1);
                await armazem.MarcarMortoAsync(item.Id, erro, ct);
            }
            else
            {
                var espera = Espera(item.Tentativas);
                log.LogWarning(ex, "Evento {EventoId} falhou; nova tentativa em {Espera}.", item.EventoId, espera);
                await armazem.ReagendarAsync(item.Id, erro, relogio.GetUtcNow() + espera, ct);
            }
        }

        return true;
    }
}

/// <summary>Laço de fundo: esvazia a inbox e espera um pouco quando não há nada pronto.</summary>
public sealed class TrabalhadorDaInbox(
    ProcessadorDaInbox processador, TimeProvider relogio, IConfiguration config, ILogger<TrabalhadorDaInbox> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lido na execução, não no registro: os testes desligam o laço e conduzem o processador à mão.
        if (!config.GetValue("Inbox:TrabalhadorAtivo", true))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await processador.ProcessarProximoAsync(stoppingToken))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), relogio, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Erro no laço da inbox.");
                await Task.Delay(TimeSpan.FromSeconds(1), relogio, stoppingToken);
            }
        }
    }
}
