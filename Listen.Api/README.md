# Listen-Api

Backend da plataforma **Listen**, desenvolvido em **C# (.NET 11.0)** com persistência em **PostgreSQL** via **Entity Framework Core**, focado em catálogo musical, streaming de áudio, busca progressiva via SSE, páginas de artistas, recomendações personalizadas, histórico, playlists, autenticação (JWT e Google) e busca de letras sincronizadas e simples.

## Sumário

- [Visão Geral](#visão-geral)
- [Tecnologias e Dependências](#tecnologias-e-dependências)
- [Especificações Técnicas e Endpoints](#especificações-técnicas-e-endpoints)
- [Execução Local e com Docker](#execução-local-e-com-docker)
- [Desafios Enfrentados e Soluções](#desafios-enfrentados-e-soluções)
- [Salvar no GitHub](#salvar-no-github)

## Visão Geral

O **Listen-Api** atua como camada de serviços e agregação para o frontend **Listen-Desktop**. Ele combina consulta ao catálogo do YouTube (`YoutubeExplode`), enriquecimento de metadados/capas/artistas relacionados (Deezer e TheAudioDB), cache em memória e banco relacional para persistir sinais de escuta, curtidas, histórico, sessões de reprodução e playlists.

## Tecnologias e Dependências

- **Runtime e Framework:** .NET 11.0 / ASP.NET Core Minimal APIs (`MapGroup`, endpoints assíncronos, `CancellationToken`)
- **Banco de Dados:** PostgreSQL (`listen-postgres`) com `Npgsql.EntityFrameworkCore.PostgreSQL` e `Microsoft.EntityFrameworkCore`
- **Cache:** `IMemoryCache` para respostas quentes de busca, álbuns, perfis de artistas, streams e letras
- **Catálogo e Áudio:** `YoutubeExplode` (`YoutubeExplode.Search`, `YoutubeExplode.Playlists`, `YoutubeExplode.Channels`, `YoutubeExplode.Videos.Streams`)
- **Enriquecimento de Mídia e Letras:** APIs do Deezer, TheAudioDB, **LRCLIB** (`/api/get` e `/api/search`) e fallback **lyrics.ovh**
- **Autenticação:** JWT (`Auth:JwtSecret` / `Auth__JwtSecret` com mínimo de 32 caracteres) e integração com login Google
- **Containerização e Dev Loop:** Docker Desktop (`mcr.microsoft.com/dotnet/sdk:11.0` com `dotnet watch run`)

## Especificações Técnicas e Endpoints

### Variáveis de Ambiente Principais

| Variável | Descrição | Exemplo / Observação |
| :--- | :--- | :--- |
| `ASPNETCORE_URLS` | URLs de escuta dentro do container | `http://+:8080` (mapeada para `5000:8080` no host) |
| `ConnectionStrings__DefaultConnection` | String de conexão do PostgreSQL | `Host=host.docker.internal;Port=5432;Database=listendb;Username=listen;Password=...` |
| `Auth__JwtSecret` | Chave secreta para assinatura JWT | Mínimo de **32 caracteres** (obrigatória na inicialização) |

### Endpoints de Catálogo (`CatalogEndpoints`)

- `GET /api/catalog/trending` — Busca faixas em alta, aplica `TrackRankingService`, persiste candidatos ranqueados via `CatalogRepositoryService` e retorna a lista ordenada.
- `GET /api/catalog/search?q=...` — Consulta cache do repositório/catálogo com ranking e persistência assíncrona.
- `GET /api/catalog/search/stream?q=...` — Streaming via **Server-Sent Events (`text/event-stream`)** emitindo eventos incrementais (`tracks`, `albums`, `artists` e `done`) com controle de concorrência e cancelamento (`CancellationToken`).
- `GET /api/catalog/search/overview?q=...` — Retorna visão consolidada de artistas, álbuns e faixas.
- `GET /api/catalog/artist/{name}` — Monta o perfil do artista (top faixas, álbuns, singles, artistas relacionados e faixas da biblioteca do usuário autenticado via `UserTrackSignals`).
- `GET /api/catalog/lyrics?title=...&artist=...&durationSeconds=...` — Delega para `YouTubeProvider.GetLyricsAsync`, limpando títulos/artistas, consultando LRCLIB (busca direta e busca por termo) com parse de timestamps `[mm:ss.xx]` e recorrendo ao `lyrics.ovh` quando necessário.
- `GET /api/catalog/stream/{videoId}` — Resolve a URL do stream de áudio de maior bitrate via `YoutubeExplode` (com cache) e redireciona (`Results.Redirect`).

## Execução Local e com Docker

Subir o banco e o container de desenvolvimento com `dotnet watch` e hot reload:

```powershell
docker start listen-postgres
docker rm -f listen-api-dev
cd "C:\Users\paulo\OneDrive\Documentos\Projetos\Listen-Api"
docker run -d --name listen-api-dev `
  -p 5000:8080 `
  -v "${PWD}:/app" `
  -w /app `
  -e ASPNETCORE_URLS="http://+:8080" `
  -e ConnectionStrings__DefaultConnection="Host=host.docker.internal;Port=5432;Database=listendb;Username=listen;Password=listen_dev_password" `
  -e Auth__JwtSecret="listen_dev_jwt_secret_key_32_chars_min_123456" `
  [mcr.microsoft.com/dotnet/sdk:11.0](https://mcr.microsoft.com/dotnet/sdk:11.0) dotnet watch run --project Listen.Api/Listen.Api.csproj --no-launch-profile

  docker logs -f listen-api-dev

Desafios Enfrentados e Soluções

    Validação estrita de Auth__JwtSecret no startup: A aplicação lança InvalidOperationException caso o segredo JWT tenha menos de 32 caracteres ou não esteja configurado. Solução: garantir -e Auth__JwtSecret=... com 32+ caracteres no comando de execução do container.

    Cobertura de letras com títulos sujos do YouTube: Títulos com sufixos (Official Audio, Live, feat.) ou canais  - Topic reduziam acertos exatos. Solução: centralizar GetLyricsAsync no YouTubeProvider com higienização de título/artista, busca direta + busca por candidatos no LRCLIB, parser de LRC sincronizado e fallback no lyrics.ovh.

    Concorrência e cancelamento no SSE (/api/catalog/search/stream): Múltiplas tarefas paralelas (tracks, albums, artists) escrevendo no mesmo HttpResponse.Body exigiram sincronização com SemaphoreSlim e tratamento limpo de OperationCanceledException quando o usuário digita rápido ou cancela a busca.

    Resolução de capas e imagens de artistas: Combinação de thumbnails do YouTube com consultas a fontes externas e timeouts (CancellationTokenSource.CreateLinkedTokenSource) para evitar que buscas lentas travem o carregamento de álbuns e perfis de artistas.