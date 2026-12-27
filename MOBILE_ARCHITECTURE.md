# Arquitetura Recomendada — Listen Mobile (Android)

> **Data:** 2026-12-17  
> **Baseado em:** Auditoria da Listen-Api (MOBILE_API_AUDIT.md)  
> **Stack Alvo:** Kotlin, Jetpack Compose, AndroidX Media3 (ExoPlayer, MediaLibraryService), Hilt, Room, DataStore, Retrofit, Coroutines/Flow

---

## 1. Visão Geral da Arquitetura

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                         LISTEN MOBILE (Android App)                         │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐   │
│  │   UI Layer   │  │  Domain      │  │   Data       │  │  Platform    │   │
│  │  (Compose)   │◀─│  Layer       │◀─│   Layer      │◀─│  (Media3,    │   │
│  │              │  │  (UseCases)  │  │  (Repository)│  │   System)    │   │
│  └──────────────┘  └──────────────┘  └──────────────┘  └──────────────┘   │
│         │                │                │                │               │
│         ▼                ▼                ▼                ▼               │
│  ┌──────────────────────────────────────────────────────────────────────┐  │
│  │                    DI Container (Hilt)                                │  │
│  └──────────────────────────────────────────────────────────────────────┘  │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
                              │
                              ▼ HTTPS/JSON
┌─────────────────────────────────────────────────────────────────────────────┐
│                         LISTEN-API (Backend)                                │
│  Auth • Catalog • Library • Playlists • Recommendations • Playback         │
└─────────────────────────────────────────────────────────────────────────────┘
```

### Princípios
- **Offline-capable**: Room como cache; API como source of truth
- **Unidirectional Data Flow**: StateFlow → UI; Events → UseCases → Repository
- **Separation of Concerns**: Player (Media3) independente da navegação UI
- **Testabilidade**: UseCases puros, Repository interfaces, Fake implementations
- **Proporcionalidade**: Estrutura mínima para POC; expandir conforme necessidade

---

## 2. Organização de Pacotes (Mínima para POC)

```
listen-mobile/
├── app/                          # Application entry point, Hilt setup
├── core/
│   ├── common/                   # Extensions, constants, Result<T>, sealed classes
│   ├── di/                       # Hilt modules (NetworkModule, DatabaseModule, etc.)
│   ├── network/                  # Retrofit config, interceptors, error handling
│   ├── database/                 # Room database, DAOs, migrations
│   ├── datastore/                # Preferences DataStore (settings, tokens)
│   └── media/                    # Media3 wrappers, custom MediaSource
├── data/
│   ├── api/                      # Retrofit services, DTOs, mappers
│   ├── repository/               # Repository implementations
│   │   ├── auth/
│   │   ├── catalog/
│   │   ├── library/
│   │   ├── playlists/
│   │   ├── social/
│   │   └── recommendations/
│   └── local/                    # Local-only data (cache, offline queue)
├── domain/
│   ├── model/                    # Domain entities (clean, no annotations)
│   ├── repository/               # Repository interfaces (contracts)
│   └── usecase/                  # Use cases (single responsibility)
│       ├── auth/
│       ├── catalog/
│       ├── library/
│       ├── playlists/
│       ├── social/
│       ├── recommendations/
│       └── playback/
├── presentation/
│   ├── navigation/               # Navigation graph, routes, deep links
│   ├── ui/
│   │   ├── auth/
│   │   ├── home/
│   │   ├── search/
│   │   ├── artist/
│   │   ├── album/
│   │   ├── library/
│   │   ├── playlists/
│   │   ├── profile/
│   │   ├── settings/
│   │   └── player/               # Mini player, full screen player
│   ├── viewmodel/                # ViewModels (UI state holders)
│   └── theme/                    # Material3 theme, tokens
└── player/                       # Media3 Service (mesmo processo para POC)
    ├── ListenMediaLibraryService
    ├── ListenSessionCallback
    └── ListenMediaSourceResolver
```

---

## 3. Integração com a API Atual

### 3.1 Cliente HTTP (Retrofit + Kotlin Serialization)

```kotlin
// core/network/NetworkModule.kt
@Module
@InstallIn(SingletonComponent::class)
object NetworkModule {
    @Provides
    @Singleton
    fun provideOkHttpClient(
        @ApplicationContext context: Context,
        authInterceptor: AuthInterceptor,
        loggingInterceptor: HttpLoggingInterceptor
    ): OkHttpClient = OkHttpClient.Builder()
        .addInterceptor(authInterceptor)
        .addInterceptor(loggingInterceptor)
        .addInterceptor(RetryInterceptor(3)) // Backoff exponencial com Retry-After
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .writeTimeout(30, TimeUnit.SECONDS)
        .build()

    @Provides
    @Singleton
    fun provideRetrofit(okHttpClient: OkHttpClient, @Named("baseUrl") baseUrl: String): Retrofit =
        Retrofit.Builder()
            .baseUrl(baseUrl)
            .client(okHttpClient)
            .addConverterFactory(Json.asConverterFactory("application/json".toMediaType()))
            .build()
}
```

**Notas:**
- Usa **Kotlin Serialization (Json)** exclusivamente — não mistura com Moshi
- APIs `suspend` do Retrofit **não precisam** de `CoroutineCallAdapterFactory`
- `Result<T>` não é padrão em interfaces Retrofit; prefira `suspend fun` + exceções ou sealed result wrapper no nível de UseCase

### 3.2 AuthInterceptor

```kotlin
// core/network/AuthInterceptor.kt
class AuthInterceptor @Inject constructor(
    private val tokenProvider: TokenProvider
) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        val accessToken = tokenProvider.accessToken
            ?: return chain.proceed(chain.request()) // Endpoints públicos

        val request = chain.request().newBuilder()
            .addHeader("Authorization", "Bearer $accessToken")
            .build()
        return chain.proceed(request)
    }
}
```

### 3.3 RetryInterceptor (Corrigido)

```kotlin
// core/network/RetryInterceptor.kt
class RetryInterceptor(private val maxRetries: Int) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        var request = chain.request()
        var retries = 0
        while (true) {
            val response = chain.proceed(request)
            val retryAfter = response.header("Retry-After")
            val shouldRetry = response.code == 503
                && retries < maxRetries
                && retryAfter != null
                && retryAfter.toLongOrNull() != null

            if (shouldRetry) {
                val delaySeconds = retryAfter.toLong()
                // NOTA: Thread.sleep bloqueia a thread. Em produção, use OkHttp EventListener
                // ou faça retry no nível da coroutine (UseCase) com delay não-bloqueante.
                Thread.sleep(delaySeconds * 1000)
                retries++
                continue
            }
            return response
        }
    }
}
```

**Observação:** `Thread.sleep` bloqueia a thread de I/O do OkHttp. Para POC é aceitável; para produção, implemente retry no UseCase com `delay()` e `withTimeout()`, respeitando cancelamento de coroutine.

### 3.4 Mapeamento de DTOs → Domain Models

```kotlin
// data/api/mapper/TrackMapper.kt
fun YouTubeCatalogTrack.toDomain(): Track = Track(
    id = TrackId(provider = provider, externalId = externalId),
    title = title,
    artist = artist,
    album = album.ifBlank { null },
    duration = Duration.ofSeconds(durationSeconds.toLong()),
    artworkUrl = artworkUrl.ifBlank { null },
    streamUrl = streamUrl, // Proxy URL: /api/catalog/stream/{videoId}
    provider = provider,
    externalId = externalId,
    trackNumber = trackNumber
)

// Domain model (clean)
data class Track(
    val id: TrackId,
    val title: String,
    val artist: String,
    val album: String?,
    val duration: Duration,
    val artworkUrl: String?,
    val streamUrl: String, // Sempre proxy URL
    val provider: String,
    val externalId: String,
    val trackNumber: Int? = null
) {
    val videoId: String? get() = if (provider == "youtube") externalId else null
}

// TrackId como data class (value class não suporta múltiplas propriedades)
data class TrackId(
    val provider: String,
    val externalId: String
) {
    override fun toString() = "$provider::$externalId"
}
```

### 3.5 Endpoints Mapeados (Retrofit Service)

```kotlin
// data/api/ListenApiService.kt
interface ListenApiService {
    // Auth
    @POST("/api/auth/register")
    suspend fun register(@Body request: RegisterRequest): AuthResponse

    @POST("/api/auth/login")
    suspend fun login(@Body request: LoginRequest): AuthResponse

    @POST("/api/auth/google")
    suspend fun loginWithGoogle(@Body request: GoogleLoginRequest): AuthResponse

    @GET("/api/auth/me")
    suspend fun getProfile(): UserProfileResponse

    // Catalog
    @GET("/api/catalog/trending")
    suspend fun getTrending(): List<Track>

    @GET("/api/catalog/search")
    suspend fun search(@Query("q") query: String): List<Track>

    @GET("/api/catalog/search/overview")
    suspend fun searchOverview(@Query("q") query: String): SearchOverviewResponse

    @GET("/api/catalog/artist/{name}")
    suspend fun getArtistProfile(@Path("name") name: String): ArtistProfileResponse

    @GET("/api/catalog/artist/{name}/albums")
    suspend fun getArtistAlbums(@Path("name") name: String): List<AlbumSummary>

    @GET("/api/catalog/albums/{provider}/{albumId}/tracks")
    suspend fun getAlbumTracks(
        @Path("provider") provider: String,
        @Path("albumId") albumId: String,
        @Query("artist") artist: String,
        @Query("album") album: String
    ): AlbumTracklistResponse

    @GET("/api/catalog/lyrics")
    suspend fun getLyrics(
        @Query("title") title: String,
        @Query("artist") artist: String,
        @Query("durationSeconds") duration: Int?
    ): LyricsResponse

    @GET("/api/catalog/stream/{videoId}")
    suspend fun streamTrack(@Path("videoId") videoId: String): Response<ResponseBody>

    // Library
    @GET("/api/library/likes")
    suspend fun getLikes(): List<Track>

    @POST("/api/library/likes/toggle")
    suspend fun toggleLike(@Body track: Track): LikeToggleResponse

    @GET("/api/library/history")
    suspend fun getHistory(): List<Track>

    @POST("/api/library/history")
    suspend fun addToHistory(@Body track: Track): Unit

    @DELETE("/api/library/history")
    suspend fun clearHistory(): Unit

    @GET("/api/library/session")
    suspend fun getPlaybackSession(): PlaybackSessionDto

    @PUT("/api/library/session")
    suspend fun savePlaybackSession(@Body session: PlaybackSessionDto): Unit

    // Playlists
    @GET("/api/playlists")
    suspend fun getPlaylists(): List<PlaylistSummary>

    @POST("/api/playlists")
    suspend fun createPlaylist(@Body request: CreatePlaylistRequest): PlaylistSummary

    @GET("/api/playlists/{id}")
    suspend fun getPlaylist(@Path("id") id: UUID): PlaylistDetail

    @PATCH("/api/playlists/{id}")
    suspend fun updatePlaylist(@Path("id") id: UUID, @Body request: UpdatePlaylistRequest): PlaylistSummary

    @DELETE("/api/playlists/{id}")
    suspend fun deletePlaylist(@Path("id") id: UUID): Unit

    @POST("/api/playlists/{id}/tracks")
    suspend fun addTrackToPlaylist(@Path("id") id: UUID, @Body track: Track): Unit

    @PUT("/api/playlists/{id}/tracks/reorder")
    suspend fun reorderPlaylistTracks(@Path("id") id: UUID, @Body request: ReorderRequest): Unit

    @DELETE("/api/playlists/{id}/tracks/{provider}/{externalId}")
    suspend fun removeTrackFromPlaylist(
        @Path("id") id: UUID,
        @Path("provider") provider: String,
        @Path("externalId") externalId: String
    ): Unit

    // Social
    @GET("/api/users/search")
    suspend fun searchUsers(
        @Query("q") query: String,
        @Query("offset") offset: Int = 0,
        @Query("limit") limit: Int = 20
    ): UserSearchResponse

    @GET("/api/users/me")
    suspend fun getCurrentUser(): PublicUserResponse

    @GET("/api/users/{username}")
    suspend fun getPublicProfile(@Path("username") username: String): PublicUserResponse

    @GET("/api/users/{username}/top-tracks")
    suspend fun getUserTopTracks(
        @Path("username") username: String,
        @Query("offset") offset: Int = 0,
        @Query("limit") limit: Int = 20
    ): PagedResponse<Track>

    // Recommendations
    @GET("/api/recommendations")
    suspend fun getRecommendations(): RecommendationsResponse

    @GET("/api/recommendations/track")
    suspend fun getTrackRadio(
        @Query("provider") provider: String,
        @Query("externalId") externalId: String,
        @Query("limit") limit: Int = 20,
        @Query("exclude") exclude: String? = null,
        @Query("sessionId") sessionId: String? = null
    ): TrackRadioResponse

    @POST("/api/recommendations/events")
    suspend fun recordListeningEvent(@Body event: ListeningEventRequest): Unit

    // Playback Resolution
    @POST("/api/playback/resolve")
    suspend fun resolvePlayback(@Body request: PlaybackResolveRequest): PlaybackResolutionDto

    @POST("/api/playback/availability")
    suspend fun checkAvailability(@Body request: PlaybackResolveRequest): TrackAvailabilityDto
}
```

---

## 4. Fluxo de Autenticação

### 4.1 Estado de Autenticação

```kotlin
// domain/model/auth/AuthState.kt
sealed interface AuthState {
    data class Authenticated(val accessToken: String, val expiresAt: Instant, val user: UserProfile) : AuthState
    object Unauthenticated : AuthState
    data class Authenticating(val method: AuthMethod) : AuthState
    data class Error(val message: String) : AuthState
}

enum class AuthMethod { EMAIL_PASSWORD, GOOGLE_ID_TOKEN }
```

**Nota:** `GOOGLE_OAUTH_CODE` removido — backend não implementa PKCE/token exchange endpoint.

### 4.2 TokenProvider (DataStore + Memory)

```kotlin
// core/datastore/TokenProvider.kt
interface TokenProvider {
    suspend fun getAccessToken(): String?
    suspend fun getExpiresAt(): Instant?
    suspend fun getUserId(): UUID?

    suspend fun setTokens(accessToken: String, expiresAt: Instant, userId: UUID)
    suspend fun clearTokens()
    suspend fun updateAccessToken(newToken: String, newExpiresAt: Instant)
}

// Implementação com DataStore (preferences padrão — NÃO criptografado por padrão)
// Para produção, usar EncryptedSharedPreferences ou Security library
class DataStoreTokenProvider @Inject constructor(
    @ApplicationContext context: Context
) : TokenProvider {
    private val dataStore = preferencesDataStore(context, "auth_tokens")

    override suspend fun getAccessToken(): String? = dataStore.data.map { it[ACCESS_TOKEN_KEY] }.first()
    override suspend fun getExpiresAt(): Instant? = dataStore.data.map { it[EXPIRES_AT_KEY]?.let { Instant.ofEpochMilli(it) } }.first()
    override suspend fun getUserId(): UUID? = dataStore.data.map { it[USER_ID_KEY]?.let { UUID.fromString(it) } }.first()

    override suspend fun setTokens(accessToken: String, expiresAt: Instant, userId: UUID) {
        dataStore.edit {
            it[ACCESS_TOKEN_KEY] = accessToken
            it[EXPIRES_AT_KEY] = expiresAt.toEpochMilli()
            it[USER_ID_KEY] = userId.toString()
        }
    }

    override suspend fun clearTokens() = dataStore.edit { it.clear() }

    override suspend fun updateAccessToken(newToken: String, newExpiresAt: Instant) {
        dataStore.edit {
            it[ACCESS_TOKEN_KEY] = newToken
            it[EXPIRES_AT_KEY] = newExpiresAt.toEpochMilli()
        }
    }
}
```

**Notas:**
- **Getters são `suspend`** — não usar `runBlocking` em properties
- DataStore **não é criptografado por padrão**; para produção usar `EncryptedSharedPreferences` ou `androidx.security:security-crypto`
- `refreshToken` omitido — backend não suporta

### 4.3 Fluxo Login Google (O que a API Suporta Hoje)

```kotlin
// domain/usecase/auth/LoginWithGoogleUseCase.kt
class LoginWithGoogleUseCase @Inject constructor(
    private val api: ListenApiService,
    private val tokenProvider: TokenProvider,
    private val googleSignInClient: GoogleSignInClient
) {
    // Único fluxo suportado HOJE: Google ID Token
    suspend fun executeWithIdToken(): Result<AuthState> = try {
        val account = googleSignInClient.signInIntent.awaitResult()
        val idToken = account.idToken ?: return Result.failure(IllegalStateException("ID Token nulo"))
        
        val response = api.loginWithGoogle(GoogleLoginRequest(idToken))
        tokenProvider.setTokens(response.accessToken, response.expiresAtUtc, response.user.id)
        Result.success(AuthState.Authenticated(response.accessToken, response.expiresAtUtc, response.user.toDomain()))
    } catch (e: Exception) { Result.failure(e) }

    // OAuth Code Flow com PKCE NÃO EXISTE no backend atual.
    // Requereria novos endpoints: GET /auth/google/start (JSON) + POST /auth/google/token
}
```

### 4.4 Renovação de Token (Quando Backend Suportar)

```kotlin
// core/network/AuthInterceptor.kt (futuro)
class AuthInterceptor @Inject constructor(
    private val tokenProvider: TokenProvider,
    private val authApi: AuthApiService
) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val accessToken = tokenProvider.getAccessToken().await()
            ?: return chain.proceed(request)

        val expiresAt = tokenProvider.getExpiresAt().await()
            ?: return chain.proceed(request)

        // Buffer 5 min
        if (Instant.now().plusSeconds(300) >= expiresAt) {
            val newToken = refreshTokenSafely()
            if (newToken != null) {
                return chain.proceed(request.newBuilder()
                    .addHeader("Authorization", "Bearer $newToken")
                    .build())
            }
        }
        return chain.proceed(request.newBuilder()
            .addHeader("Authorization", "Bearer $accessToken")
            .build())
    }

    private fun refreshTokenSafely(): String? = runBlocking {
        // Requer backend com POST /auth/refresh
        // Implementar quando endpoint existir
        null
    }
}
```

---

## 5. Estratégia de Persistência Local (Room)

### 5.1 Entidades Room

```kotlin
// core/database/entity/TrackEntity.kt
@Entity(
    tableName = "tracks",
    indices = [Index(value = ["provider", "externalId"], unique = true)]
)
data class TrackEntity(
    @PrimaryKey val id: String, // "provider::externalId"
    val provider: String,
    val externalId: String,
    val title: String,
    val artist: String,
    val album: String?,
    val durationSeconds: Int,
    val artworkUrl: String?,
    val streamUrl: String, // Proxy URL
    val trackNumber: Int? = null,
    val updatedAt: Long = System.currentTimeMillis()
)

// core/database/entity/PlaylistEntity.kt
@Entity(
    tableName = "playlists",
    foreignKeys = [ForeignKey(entity = UserEntity::class, parentColumns = ["id"], childColumns = ["userId"], onDelete = CASCADE)]
)
data class PlaylistEntity(
    @PrimaryKey val id: UUID,
    val userId: UUID,
    val name: String,
    val description: String?,
    val isPublic: Boolean,
    val coverUrl: String?,
    val updatedAt: Long,
    val version: Int = 1 // Optimistic locking
)

@Entity(
    tableName = "playlist_tracks",
    primaryKeys = ["playlistId", "trackId"],
    foreignKeys = [
        ForeignKey(entity = PlaylistEntity::class, parentColumns = ["id"], childColumns = ["playlistId"], onDelete = CASCADE),
        ForeignKey(entity = TrackEntity::class, parentColumns = ["id"], childColumns = ["trackId"], onDelete = CASCADE)
    ]
)
data class PlaylistTrackEntity(
    val playlistId: UUID,
    val trackId: String,
    val position: Int,
    val addedAt: Long
)

// core/database/entity/PlaybackSessionEntity.kt
@Entity(tableName = "playback_session")
data class PlaybackSessionEntity(
    @PrimaryKey val userId: UUID,
    val currentTrackId: String?,
    val positionSeconds: Double,
    val shuffle: Boolean,
    val repeatMode: String,
    val queueJson: String, // Serialized TrackEntity.id[]
    val updatedAt: Long,
    val version: Int = 1
)
```

### 5.2 DAOs

```kotlin
// core/database/dao/TrackDao.kt
@Dao
interface TrackDao {
    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun upsertAll(tracks: List<TrackEntity>)

    @Query("SELECT * FROM tracks WHERE id = :id")
    suspend fun getById(id: String): TrackEntity?

    @Query("SELECT * FROM tracks WHERE id IN (:ids)")
    suspend fun getByIds(ids: List<String>): List<TrackEntity>

    @Query("DELETE FROM tracks WHERE updatedAt < :threshold")
    suspend fun cleanupOld(threshold: Long)
}

// core/database/dao/PlaylistDao.kt
@Dao
interface PlaylistDao {
    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun upsertPlaylist(playlist: PlaylistEntity)

    @Query("SELECT * FROM playlists WHERE userId = :userId ORDER BY updatedAt DESC")
    fun getUserPlaylists(userId: UUID): Flow<List<PlaylistEntity>>

    @Transaction
    @Query("SELECT * FROM playlists WHERE id = :id")
    suspend fun getPlaylistWithTracks(id: UUID): PlaylistWithTracks?

    @Query("UPDATE playlists SET version = version + 1 WHERE id = :id AND version = :expectedVersion")
    suspend fun incrementVersion(id: UUID, expectedVersion: Int): Int
}

// core/database/dao/PlaybackSessionDao.kt
@Dao
interface PlaybackSessionDao {
    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun upsert(session: PlaybackSessionEntity)

    @Query("SELECT * FROM playback_session WHERE userId = :userId")
    suspend fun get(userId: UUID): PlaybackSessionEntity?

    @Query("UPDATE playback_session SET version = version + 1 WHERE userId = :userId AND version = :expectedVersion")
    suspend fun incrementVersion(userId: UUID, expectedVersion: Int): Int
}
```

### 5.3 Repository Pattern (Cache-First para Catálogo)

```kotlin
// data/repository/catalog/CatalogRepositoryImpl.kt
class CatalogRepositoryImpl @Inject constructor(
    private val api: ListenApiService,
    private val trackDao: TrackDao,
    private val networkMonitor: NetworkMonitor
) : CatalogRepository {

    override fun search(query: String): Flow<Result<List<Track>>> = flow {
        // 1. Tentar cache local primeiro (rápido)
        val cached = trackDao.searchCached(query) // Implementar FTS ou LIKE
        if (cached.isNotEmpty()) emit(Result.success(cached.map { it.toDomain() }))

        // 2. Se online, buscar API
        if (networkMonitor.isConnected) {
            try {
                val response = api.search(query)
                val tracks = response.map { it.toEntity() }
                trackDao.upsertAll(tracks)
                emit(Result.success(response))
            } catch (e: Exception) {
                emit(Result.failure(e))
            }
        } else {
            emit(Result.failure(OfflineException()))
        }
    }.flowOn(Dispatchers.IO)

    override suspend fun getTrackRadio(seed: Track, limit: Int): Result<List<Track>> {
        // Track Radio não cacheia — sempre online
        return try {
            val response = api.getTrackRadio(seed.provider, seed.externalId, limit)
            Result.success(response.recommendations.map { it.toDomain() })
        } catch (e: Exception) {
            Result.failure(e)
        }
    }
}
```

**Nota:** `Result<T>` aqui é um sealed class do domínio (`core/common/Result.kt`), não `kotlin.Result`.

### 5.4 Sincronização (WorkManager — Não Loop Infinito)

```kotlin
// data/sync/SyncWorker.kt
class SyncWorker @AssistedInject constructor(
    @Assisted context: Context,
    @Assisted params: WorkerParameters,
    private val libraryRepository: LibraryRepository,
    private val playlistRepository: PlaylistRepository,
    private val sessionRepository: PlaybackSessionRepository,
    private val tokenProvider: TokenProvider
) : CoroutineWorker(context, params) {

    override suspend fun doWork(): Result = try {
        val token = tokenProvider.getAccessToken().await()
        if (token == null) return Result.retry()

        // 1. Playback session (merge inteligente)
        sessionRepository.sync()

        // 2. Likes (merge por timestamp)
        libraryRepository.syncLikes()

        // 3. History (append-only, max 30)
        libraryRepository.syncHistory()

        // 4. Playlists (version check)
        playlistRepository.sync()

        Result.success()
    } catch (e: Exception) {
        Result.retry()
    }
}
```

**Agendamento:** `PeriodicWorkRequestBuilder<SyncWorker>(15, TimeUnit.MINUTES).build()`

---

## 6. Camadas de Responsabilidade

| Camada | Responsabilidade | Exemplos |
|--------|------------------|----------|
| **UI (Compose)** | Render state, handle events, navigation | `HomeScreen`, `ArtistScreen`, `PlayerComposable` |
| **ViewModel** | UI state holder, expose StateFlow, handle lifecycle | `HomeViewModel`, `PlayerViewModel` |
| **UseCase** | Single business operation, orchestrates repositories | `SearchTracksUseCase`, `ToggleLikeUseCase`, `GetTrackRadioUseCase` |
| **Repository** | Data coordination (API + DB + Cache), mapping | `CatalogRepositoryImpl`, `LibraryRepositoryImpl` |
| **DataSource (API/DB)** | Raw data access, DTO ↔ Entity mapping | `ListenApiService`, `TrackDao` |
| **Platform (Media3)** | Playback, background, notifications, MediaController | `ListenMediaLibraryService`, `ListenMediaSourceResolver` |

---

## 7. Necessidades de Alterações Futuras no Backend

> Separadas por prioridade real.

| Prioridade | Alteração | Endpoint/Schema | Impacto Android |
|------------|-----------|-----------------|-----------------|
| **POC** | Nenhuma obrigatória | — | JWT 30d é limitação conhecida |
| **Produção** | Refresh Token Rotation | `POST /auth/refresh`, `User.refreshTokenHash` | Elimina re-login forçado |
| **Produção** | Direct Stream URL Assinada | `GET /playback/stream-url?videoId=&ttl=` | ExoPlayer direct, renovação proativa |
| **Produção** | Google OAuth PKCE + JSON | `GET /auth/google/start` (JSON), `POST /auth/google/token` | Fluxo nativo Android |
| **Produção** | Versionamento Otimista | `Playlists.version`, `UserPlaybackSession.version` | Previne conflitos multi-device |
| **Futuro** | User Settings Table | Nova tabela `UserSettings` | Volume, reduce motion, qualidade |
| **Futuro** | Avatar Proxy/CDN | `GET /users/avatar/{userId}` | Privacidade, cache, fallback |
| **Futuro** | Playback Health Check | `GET /playback/health/{provider}/{externalId}` | UI mostra disponibilidade antes de tocar |
| **Futuro** | WebSocket Sync | Novo `/ws` endpoint | Sync instantâneo entre devices |
| **Futuro** | Configuração Histórico | `UserSettings.historyLimit` | Remove hardcode 30 |
| **Futuro** | Melhorias Track Radio | Fallback MBID | Disponibilidade quando MBID ausente |

---

## 8. Decisões Pendentes de Validação

| Decisão | Opções | Critério de Escolha |
|---------|--------|---------------------|
| **Media3: Processo** | Mesmo processo (POC) vs `:media` (produção) | Mesmo processo simplifica IPC para POC |
| **Cache de artwork** | Coil (recomendado) | Kotlin-first, Compose integration |
| **Navegação** | Navigation Compose (oficial) | Suficiente para iniciar |
| **Offline queue** | Room `PendingAction` + WorkManager | Quando necessário |
| **Track Radio sessionId** | Manter no UseCase para paginação | Backend usa `sessionId` para `hasMore` |
| **Qualidade de stream** | Não configurável no backend | Aguardar endpoint |

---

## 9. Diagrama de Sequência: Playback Inicial

```mermaid
sequenceDiagram
    participant UI as Player UI
    participant VM as PlayerViewModel
    participant UC as PlayTrackUseCase
    participant Repo as LibraryRepository
    participant API as ListenApiService
    participant Media3 as ListenMediaLibraryService
    participant ExoPlayer as ExoPlayer

    UI->>VM: play(track)
    VM->>UC: execute(track)
    UC->>Repo: resolvePlayback(track)
    Repo->>API: POST /playback/resolve
    API-->>Repo: PlaybackResolutionDto { modality, streamUrl, embedVideoId }
    alt modality == LICENSED_STREAM
        Repo-->>UC: MediaItem(streamUrl) // URL direta autorizada (futuro)
    else modality == YOUTUBE_EMBED
        Repo-->>UC: MediaItem(embedVideoId) // Requer YouTube Player separado
    else UNAVAILABLE
        Repo-->>UC: Error
    end
    UC-->>VM: MediaItem ou Error
    VM->>Media3: mediaController.setMediaItem(mediaItem)
    Media3->>ExoPlayer: prepare(mediaItem)
    ExoPlayer->>Backend: GET /api/catalog/stream/{videoId} (Range headers) — PROXY ATUAL
    Backend-->>ExoPlayer: Audio stream (proxied)
    ExoPlayer-->>UI: PlaybackState.PLAYING
```

---

## 10. Configuração de Build (Gradle)

```kotlin
// build.gradle.kts (app)
dependencies {
    // Core
    implementation("androidx.core:core-ktx:1.13.0")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.8.0")
    implementation("androidx.activity:activity-compose:1.9.0")

    // Compose
    implementation(platform("androidx.compose:compose-bom:2024.08.00"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.ui:ui-tooling-preview")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.runtime:runtime-livedata")
    implementation("androidx.navigation:navigation-compose:2.8.0")

    // Hilt
    implementation("com.google.dagger:hilt-android:2.51")
    kapt("com.google.dagger:hilt-compiler:2.51")
    implementation("androidx.hilt:hilt-navigation-compose:1.2.0")

    // Room
    implementation("androidx.room:room-runtime:2.6.1")
    implementation("androidx.room:room-ktx:2.6.1")
    kapt("androidx.room:room-compiler:2.6.1")

    // DataStore
    implementation("androidx.datastore:datastore-preferences:1.1.1")
    implementation("androidx.security:security-crypto:1.1.0-alpha06") // Para produção

    // Retrofit + Kotlin Serialization
    implementation("com.squareup.retrofit2:retrofit:2.11.0")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.6.3")

    // Media3 (ExoPlayer + MediaLibraryService)
    implementation("androidx.media3:media3-exoplayer:1.4.0")
    implementation("androidx.media3:media3-session:1.4.0")
    implementation("androidx.media3:media3-ui:1.4.0")
    implementation("androidx.media3:media3-common:1.4.0")

    // Google Sign-In
    implementation("com.google.android.gms:play-services-auth:21.0.0")

    // Coil (Imagens)
    implementation("io.coil-kt:coil-compose:2.6.0")

    // Coroutines + Flow
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.0")

    // Testing
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.mockito:mockito-core:5.11.0")
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.8.0")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation("androidx.test.espresso:espresso-core:3.6.0")
}
```

---

## 11. Checklist de Implementação (Ordem Sugerida)

| Fase | Entregável | Critério de Aceite |
|------|------------|-------------------|
| **0** | Projeto base + Hilt + Room + DataStore + Retrofit | App compila, DI funciona, DB cria tabelas |
| **1** | Auth Flow (Email/Password + Google ID Token) | Login/logout persiste token, `/auth/me` funciona |
| **2** | Catálogo: Busca + Overview + Artista + Álbum | Lista tracks, navega artista/álbum, artwork carrega |
| **3** | Biblioteca: Likes + Histórico + Sessão | Toggle like, history persiste, session restore |
| **4** | Playlists: CRUD + Reorder | Criar/editar/excluir, add/remove tracks, reorder |
| **5** | Social: Perfil público + Follow | Ver perfil, seguir/deixar seguir, followers list |
| **6** | Recomendações: Home + Track Radio | Shelves carregam, track radio funciona |
| **7** | **Player Media3 (Core)** | ExoPlayer toca via proxy, background, notificação, lockscreen |
| **8** | Player Avançado | Queue, shuffle, repeat, seek, lyrics, mini-player |
| **9** | Offline/Sync (WorkManager) | Ações offline enfileiradas, sync ao reconectar |
| **10** | Settings + Polimento | Volume, reduce motion, tema, avatar, logs |

---

**Documento gerado em:** 2026-12-17  
**Versão:** 2.0 (Baseado em MOBILE_API_AUDIT.md v2)