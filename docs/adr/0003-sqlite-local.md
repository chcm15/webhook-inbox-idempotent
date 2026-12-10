# ADR 0003: SQLite como armazenamento do estudo

## Contexto

O estudo precisa rodar com um comando e testar sem rede nem Docker.

## Decisão

SQLite em modo WAL, com SQL direto. A reserva usa `UPDATE ... RETURNING` sobre um único item, e a chave única garante a idempotência mesmo com requisições simultâneas.

## Consequências

- Um único processo escreve por vez. Para várias instâncias, a troca natural é PostgreSQL com `FOR UPDATE SKIP LOCKED`, sem mudar o desenho.
- As datas ficam como texto ISO 8601 em UTC com largura fixa, para que a ordem do texto seja a ordem do tempo.
