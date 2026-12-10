# ADR 0002: inbox com chave única antes de processar

## Contexto

Remetentes de webhook reenviam quando não recebem 2xx a tempo, e às vezes reenviam mesmo depois de receber. Processar dentro da requisição deixa o remetente esperando e mistura falha de negócio com falha de entrega.

## Decisão

O receptor só valida e grava numa tabela `inbox` com chave única `(fornecedor, evento_id)`, e responde 202. Um laço de fundo processa depois.

- Mesmo id e mesmo hash do corpo: 200, sem gravar de novo.
- Mesmo id com outro corpo: 409, porque é erro do remetente ou tentativa de fraude.
- O item é reservado com prazo (lease). Se o processo cair, o prazo vence e o item volta à fila.
- Falha reagenda com espera de 10 s, 20 s, 40 s e 80 s. Na quinta falha o item vira `Morto`.

## Consequências

- O remetente recebe resposta em milissegundos e reentregas viram no máximo uma linha.
- Com o prazo vencido, um manipulador lento pode rodar duas vezes. Por isso os manipuladores também são idempotentes: o de cobrança só aplica evento com `ocorridoEm` mais novo que o último aplicado, o que também resolve a chegada fora de ordem.
- A inbox cresce. Falta limpeza por idade, maior que a janela de reentrega do remetente.
