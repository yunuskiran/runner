# DbQueue — Runner veritabanında Service Bus yerine merkezi kuyruk

Tarih: 2026-12-17 · Durum: taslak (onay bekliyor)

## Amaç ve neden

Runner içindeki plugin'ler ve flow'lar bugün kendi aralarında mesajlaşmak için harici bir Service Bus'a
ihtiyaç duyuyor. DbQueue bu ihtiyacı Runner'ın kendi veritabanında karşılar: kuyruklar tek yerde
(dashboard) yönetilir, ek altyapı gerekmez. Bir job içinden gönderilen mesajlar **outbox** ile yazılır:
yalnızca o job denemesi başarıyla biterse, job'un tamamlanmasıyla aynı transaction'da yayınlanır. Böylece
başarısız/yeniden denenen job'lar mesaj sızdırmaz veya çoğaltmaz.

## Hedefler

- Merkezi, isimli kuyruklar (Runner DB'de), Service Bus'a benzer anlamlarla:
  peek-lock alma, complete / abandon / dead-letter, teslim sayısı, en çok teslim, zamanlanmış mesaj (görünür olma zamanı),
  TTL, `MessageId` ile tekrar önleme, korelasyon ID, uygulama özellikleri (string sözlük).
- **Plugin paketi** `Runner.DbQueue.Abstractions` (NuGet; modül projesi `Runner.DbQueue` ile karışmasın diye, `artifacts/nuget`): `IDbQueue` abstraction'ı (`SendAsync`, `ReceiveAsync`,
  `CompleteAsync`, `AbandonAsync`, `DeadLetterAsync`, `RenewLockAsync`) ve `JobContext` üzerinden erişim (`context.GetDbQueue()`).
- **Flow bileşeni** `dbqueue` (tasarımcıda "DbQueue"): kuyruğa mesaj gönderir (outbox ile).
- İki varlık türü, oluşturulurken seçilir ve sonradan değişmez (Service Bus gibi):
  - **Queue (pull):** plugin `ReceiveAsync` ile peek-lock alır. Aboneliği olmaz.
  - **Topic (push):** abonelikleri olur; her mesaj her aboneliğe bir job olarak teslim edilir
    (hedef: plugin job tipi veya sabitlenmiş flow sürümü). Topic'te `ReceiveAsync` reddedilir.
- **Sessions / FIFO:** `RequiresSession` açık kuyruk/topic'te her mesajın `SessionId`'si olur; aynı session'ın mesajları
  gönderim sırasıyla ve tek tüketiciye sırayla işlenir. Session durumu (`GetState/SetState`) saklanabilir.
- **Flow bileşeni** `dbqueue` yalnız gönderim değil, `receive` / `deadletter` işlemleri de yapar (aşağıda).
- **Runner içinde tam-bir-kez:** Runner DB'si içinde kalan geçişler (gönderim → yayın, mesaj → abonelik job'u,
  alma → uzlaşma) job tamamlanmasıyla aynı transaction'da ve tekrar önleme anahtarlarıyla yapılır: her mesaj her abonelik
  için tam bir job üretir, başarılı bir job'un uzlaşması tam bir kez uygulanır.
- Dashboard: kuyruk listesi/oluşturma/ayarlar, abonelikler, mesaj sayıları (aktif, kilitli, zamanlanmış, dead-letter),
  dead-letter mesajlarını görme, yeniden kuyruğa alma, silme.
- PostgreSQL, SQL Server, SQLite; şema sürümü 11, tekrar çalıştırılabilir `--upgrade-platform`.

## Hedef dışı

- Runner dışındaki uygulamaların gönderip alması (HTTP istemcisi, API anahtarları) — kullanıcı "sadece Runner içi" dedi.
- AMQP / Service Bus SDK protokol uyumluluğu.
- Dış sistemlerdeki yan etkiler için tam-bir-kez sözü: AGENTS.md bunu yasaklar ve teknik olarak verilemez
  (bkz. "Runner içinde tam-bir-kez"). Tüketicinin dış çağrıları en az bir kez olur; `MessageId` alıcı tarafında tekrar önleme anahtarıdır.

Kullanıcı ilk taslaktaki diğer kapsam dışı maddeleri (sessions/FIFO, flow `receive`, tam-bir-kez) kapsama aldı.

## Anti-hedefler (çalışsa bile başarısızlık sayılır)

- Plugin'e DB bağlantı dizesi veya DB erişimi vermek.
- Başarısız job denemesinin mesajını yayınlamak; yeniden denemede aynı mesajı ikinci kez yayınlamak.
- Boşta iken DB'yi yoran sık sorgu (Hangfire'dan az DB yükü hedefi korunur).
- Runner.Engine'e modül referansı eklemek; Runner.Contracts kimliğini bozmak.

## Kısıtlar (AGENTS.md'den)

- Modül: `Runner.DbQueue` → `IRunnerModule`, `HostModules`, `Modules:dbqueue:Enabled`, Admin yazma öneki `/api/queues`.
- Şema sürümü benzersiz ve çekirdek sürümlerin üstünde: **11**. Sağlayıcıya özel, tekrar çalıştırılabilir SQL.
  SQL Server'da `dbo` ve anahtar kolonlarda `Latin1_General_100_BIN2`; nullable tekrar önleme anahtarı filtered unique index.
- Tüm yazmalar lease-token ve süre kontrolü ile; süreç içi kilitlerle küme doğruluğu sağlanmaz.
- Process-mode plugin çocukları IPC ile konuşur; IPC sınırlı, ebeveyn tarafında lease fencing korunur.
- Payload doğrulaması `IJobPayloadValidator` üzerinden (job, schedule, workflow).
- Roller sunucu tarafında; denetim kaydı payload/mesaj gövdesi içermez.

## Yaklaşımlar

1. **Runner DB'de outbox + kuyruk (seçilen).** Mesaj ve job durumu aynı DB'de; job içinden gönderim job tamamlanmasıyla
   atomik. Kullanıcı kurulumu yok. İş veritabanındaki değişiklikle atomik değil (hedef dışı).
2. Kullanıcının iş DB'sinde outbox tablosu + Runner relay. Gerçek iş verisi atomikliği verir ama her iş DB'sine DDL,
   sürekli tarama ve daha fazla DB yükü getirir. Kullanıcı istemedi.
3. Mesajı doğrudan job olarak kuyruğa koymak (ayrı tablo yok). Pull tüketim, dead-letter yönetimi ve fan-out modeli
   olmadığı için Service Bus yerini tutmaz.

Kullanıcı 1'i seçti ve kapsamı "sadece Runner içi" olarak belirledi.

## Tasarım

### Tablolar (şema 11)

- `DbQueues`: `Name` (PK, `^[a-zA-Z][a-zA-Z0-9_.-]{0,119}$`), `Kind` (`queue` | `topic`), `RequiresSession`, `Enabled`, `LockSeconds` (varsayılan 60),
  `MaxDeliveryCount` (10), `DefaultTtlSeconds` (null = sınırsız), `DuplicateWindowSeconds` (600), `CreatedUtc`.
- `DbQueueSubscriptions`: `Id`, `QueueName`, `Name`, `TargetKind` (`job` | `flow`), `JobType`/`PackageId`,
  `FlowName`/`FlowVersion`, `Enabled`, `MaxAttempts`. (`QueueName`,`Name`) unique.
- `DbQueueMessages`: `Id` (Guid), `SequenceNumber` (bigint, artan; FIFO sırası), `SessionId` (≤128, session'lı kuyrukta zorunlu), `QueueName`, `SubscriptionId` (topic'te: aboneliğin kopyası; null = queue mesajı
  ya da henüz abonelere dağıtılmamış topic mesajı),
  `MessageId` (≤128, tekrar önleme), `CorrelationId`, `Body` (JSON/metin, ≤256 KiB), `PropertiesJson` (≤16 KiB),
  `State` (`Staged` | `Ready` | `Locked` | `DeadLetter`), `EnqueuedUtc`, `VisibleUtc`, `ExpiresUtc`,
  `DeliveryCount`, `LockToken`, `LockedUntilUtc`, `LockOwnerJobId`, `DeadLetterReason`,
  `SourceJobId`, `SourceLeaseToken` (outbox: hangi denemenin yazdığı).
  - İndeks: (`QueueName`, `SubscriptionId`, `State`, `VisibleUtc`) alma/dağıtım yolu için.
  - `SettledByLeaseToken`: pull'da `Complete`/`DeadLetter` çağrısı ertelenmiş uzlaşma için (aşağıda).
- `DbQueueSessions`: (`QueueName`, `SubscriptionId` ['' = queue], `SessionId`) PK, `LockToken`, `LockedUntilUtc`,
  `LockOwnerJobId`, `InFlightJobId` (topic: sıradaki mesajın job'u bitene kadar), `StateJson` (≤64 KiB), `UpdatedUtc`.
  Kilit satırı session başına tek tüketiciyi zorlar; kilitler süreç içi değil DB satır kilidi + token ile korunur.
- `DbQueueDuplicates`: (`QueueName`, `MessageId`) PK, `ExpiresUtc`. Mesaj `Ready` olurken aynı transaction'da eklenir;
  satır varsa mesaj atılır. Mesajlar silinse bile pencere boyunca tekrar önleme çalışır; bakım süresi dolanları siler.
  - Tamamlanan mesaj **silinir** (Service Bus gibi); sayaçlar dashboard'da canlı sorgudan gelir.

### Gönderim (outbox)

- Job içinden `SendAsync`: satır `State=Staged`, `SourceJobId`, `SourceLeaseToken` ile; yazma lease-fenced
  (checkpoint ile aynı kontrol). Aynı job'un aynı `MessageId`'si tekrar yazılmaz (deneme başına).
- Job **başarıyla** tamamlanırken, tamamlama transaction'ı içinde o lease token'ın `Staged` satırları `Ready` olur.
  Başarısız/iptal/süresi dolmuş denemenin `Staged` satırları bakım işinde silinir.
- Engine'e modülden bağımsız bir uzantı noktası eklenir: `IJobCompletionParticipant` (tamamlama transaction'ı içinde
  çağrılır). `PlainJobCommands` hızlı yolu, katılımcı kayıtlıyken ve job'un staged mesajı varsa EF yoluna düşer
  ya da aynı SQL batch'ine eklenir (builder'ın kararı; davranış aynı olmalı).
- `MessageId` verilmezse yeni Guid. Tekrar önleme `DbQueueDuplicates` ile (pencere = `DuplicateWindowSeconds`).

### Push teslim (abonelik)

- Relay arka plan döngüsü iki adımlı, her adım sınırlı batch (ör. 100) ve
  `FOR UPDATE SKIP LOCKED` / `UPDLOCK, READPAST` ile:
  1. **Fan-out:** topic'in `Ready` ve `SubscriptionId IS NULL` mesajı, **o anda var olan** her abonelik için bir kopya
     (`SubscriptionId` dolu) olur ve orijinal silinir — tek transaction. Yeni abonelik yalnız sonraki mesajları alır.
  2. **Teslim:** **etkin** aboneliğin kopyası için bir job eklenir
     (payload: `{queue, subscription, messageId, correlationId, properties, body}`;
     `IdempotencyKey = dbqueue:{subscriptionId}:{messageId}`) ve kopya silinir — tek transaction.
     Session'lı topic'te bir aboneliğin bir session'ı için aynı anda **tek** job olur: `DbQueueSessions.InFlightJobId` dolu iken
     o session'ın sonraki kopyası (en küçük `SequenceNumber`) teslim edilmez; job son durumuna (başarı ya da dead-letter) geçince
     tamamlama katılımcısı aynı transaction'da alanı boşaltır. Yeniden denemeler sırayı bozmaz.
     Devre dışı aboneliğin kopyaları bekler (Service Bus'ta devre dışı aboneliğe benzer); abonelik silinince kopyaları da silinir.
- Teslimden sonra yeniden deneme, dead-letter ve alarm job'un mevcut mekanizmasıyla olur (abonelikteki `MaxAttempts`).
  Topic ekranı, abonelik job'larını `IdempotencyKey` öneki (`dbqueue:{subscriptionId}:`) ile listeler: dead-letter'a düşenler
  orada görünür, "yeniden kuyruğa al" mevcut job retry'ını çağırır.
- Kanal devre dışı plugin paketleri ve devre dışı flow sürümleri için teslim beklemede kalır (job claim filtresi zaten var).
  Plugin sürümü, mevcut kurala göre job eklenirken sabitlenir.
- Flow hedefi: payload `flow.run` formatında, `input` = mesaj; flow modülü DbQueue'ya referans vermez.

### Pull tüketim

- `ReceiveAsync(queue, max, ct)`: yalnız çalışan bir job içinden; `Ready` ve `VisibleUtc <= now` satırları kilitler,
  `LockToken` yeni Guid, `LockedUntilUtc = now + LockSeconds`, `LockOwnerJobId` = çağıran job, `DeliveryCount++`.
  `DeliveryCount > MaxDeliveryCount` olanlar `DeadLetter` (`max_delivery_exceeded`). TTL'i geçenler `DeadLetter` (`expired`).
- `ReceiveAsync` hemen döner; isteğe bağlı `maxWait` (≤ 20 sn) yerel `QueueSignals` + geri çekilmeli tekrar kontrol ile bekler.
  Tüketici kısa bir job'dur (zamanlanmış ya da tetiklenmiş): bir batch alır, işler, biter. Sonsuz döngüyle slot tutmak önerilmez.
- **Uzlaşma job başarısına bağlıdır (outbox ile aynı mantık):** `Complete`/`DeadLetter` lease-fenced olarak kaydedilir
  (`SettledByLeaseToken`) ama mesaj, job **başarıyla** tamamlanınca aynı transaction'da silinir/dead-letter olur.
  Job başarısız olur, iptal edilir ya da lease'i düşerse o job'un kilitleri ve kayıtlı uzlaşmaları bırakılır ve mesaj tekrar `Ready` olur.
  Böylece "complete deyip sonra çöken job" mesaj kaybetmez. `Abandon` hemen uygulanır.
- **Session'lı kuyruk:** `AcceptSessionAsync(queue, sessionId?|next, ct)` session'ı kilitler (boşta en eski mesajı olan
  session ya da adı verilen); dönen `IDbQueueSession` yalnız o session'ın mesajlarını `SequenceNumber` sırasıyla verir,
  `GetStateAsync/SetStateAsync` ve `RenewLockAsync` sunar. Kilit job'a bağlıdır; job bitince bırakılır. `SetState` da
  uzlaşma gibi job başarısında kalıcı olur.
- `RenewLock` hem `LockToken` + `LockedUntilUtc > now` hem çağıran job'un lease'i ile fenced. Kilit süresi dolan mesajlar
  alma/bakım sırasında tekrar `Ready` olur.

### Plugin paketi ve host çağrısı

- `Runner.Contracts`'a **tek** isteğe bağlı genel delege eklenir:
  `Func<string, string, CancellationToken, Task<string>>? InvokeHostAsync` (işlem adı, JSON istek → JSON yanıt).
  Böylece yeni paket plugin çıktısında taşınabilir; yalnız `Runner.Contracts` host'la paylaşılır.
- `Runner.DbQueue.Abstractions` paketi (Contracts'a bağımlı) `IDbQueue` + kayıtlar (`DbQueueMessage`, `SendOptions`) + `context.GetDbQueue()`.
  Host tarafında `dbqueue.*` işlemleri modül tarafından kaydedilen `IHostOperation` ile karşılanır.
- Process-mode: IPC'ye istek/yanıt mesajı (`host` türü, ID'li) eklenir; boyut sınırı ve ebeveyn tarafı fencing korunur.

### Flow bileşeni

- Yeni eylem tipi `dbqueue`, `operation` alanıyla:
  - `send`: `queue` (zorunlu), `body` (şablon), `messageId`, `correlationId`, `sessionId`, `properties`, `delaySeconds`.
    Outbox'tır: flow job'u başarıyla biterse yayınlanır.
  - `receive`: `queue`, `maxMessages` (1–100), `sessionId` (session'lı kuyrukta; boşsa sıradaki session), `maxWaitSeconds` (≤ 20).
    Çıktı `actions.<ad>.messages` dizisi (`body`, `messageId`, `lockToken`, `properties`, `deliveryCount`); `foreach` ile gezilir.
    Alınan mesajlar flow başarıyla bitince **otomatik complete** edilir; flow başarısız olursa bırakılır ve tekrar gelir.
  - `deadletter`: `queue`, `lockToken` (şablon, ör. `{{item.lockToken}}`), `reason` — o mesaj complete yerine dead-letter olur.
  Checkpoint gerekmez: `receive` yeniden denemede tekrar çalışır (önceki denemenin kilitleri bırakılmıştır).
- Tasarımcıda paletin "DbQueue" kartı; işlem seçimine göre form alanları, kuyruk seçimi (`/api/queues` listesinden) ve
  `receive` çıktısının referans önerilerine (`foreach` için) eklenmesi.
- DbQueue modülü kapalıysa eylem doğrulamada reddedilir.

### API ve dashboard

- `GET/POST /api/queues`, `PUT /api/queues/{name}`, `GET /api/queues/{name}/stats`,
  `GET/POST/DELETE /api/queues/{name}/subscriptions` (yalnız topic), `GET /api/queues/{name}/deadletters` (gövde önizlemesi kısaltılmış;
  topic'te başarısız abonelik job'ları), `POST .../deadletters/{id}/requeue` (teslim sayısını sıfırlar; topic'te job retry),
  `DELETE .../deadletters/{id}`, `POST /api/queues/{name}/messages` (test gönderimi, Operator).
- Yazma: kuyruk/abonelik tanımı Admin (`/api/queues`); requeue/sil/test gönderimi Operator ve `/api/queue-ops/...` altında (Admin öneki eşleşmesin diye). Denetim kaydı gövdesiz.
- Dashboard sekmesi "Kuyruklar": liste + sayaçlar, oluşturma formu, abonelik ekleme (hedef seçimi açılır listeden), dead-letter tablosu.

### DB yükü

- Relay ve süre aşımı süpürmesi mevcut `IdleBackoff` / `QueueSignals` ile; boşta sorgu sıklığı slot sayısıyla ölçeklenmez.
- Bakım: süresi dolmuş/terk edilmiş `Staged` ve TTL'i geçmiş satırlar sınırlı batch'lerle.

### Testler

- Session: aynı session'ın sırası (pull ve topic), iki tüketicinin aynı session'ı alamaması, session durumunun yalnız
  başarıda kalıcı olması, kilit süresi dolunca devralma; flow `receive` + `foreach` + otomatik complete ve başarısızlıkta tekrar teslim.
- Birim + üç sağlayıcı: outbox (başarı yayınlar, hata yayınlamaz, yeniden deneme çoğaltmaz, kayıp lease yazamaz),
  relay atomikliği (iki node aynı mesajı iki kez dağıtmaz), pull kilit/complete/abandon/dead-letter/TTL/zamanlanmış,
  tekrar önleme penceresi, upgrade tekrar çalıştırılabilirliği ve koruma, process-mode IPC, flow `dbqueue` eylemi,
  rol kontrolleri (büyük/küçük harf dahil), `smoke.py` ve `cluster_smoke.py` genişletmesi.
- Dokümantasyon: `docs/dbqueue.md`, paket README.

## Builder'a bırakılanlar

- `PlainJobCommands` hızlı yoluyla entegrasyonun tam şekli (davranış eşdeğer kalmak koşuluyla).
- İç sınıf adları, relay batch boyutu, varsayılan değerlerin ince ayarı.
