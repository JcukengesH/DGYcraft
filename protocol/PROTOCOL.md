# Minecraft Tunnel — спецификация протокола

Версия документа: 1.0
Транспортный протокол: v1
Целевая версия Minecraft Java Edition: **1.20.1 (protocol 763)**

Документ описывает две части:

1. [Подмножество Minecraft Java Protocol](#часть-a-подмножество-minecraft-java-protocol),
   которое реализуют обе стороны (клиент реализует его сам, без библиотек).
2. [Собственный транспортный протокол](#часть-b-транспортный-протокол-mtn),
   который инкапсулируется в Minecraft Custom Payload.

Соглашения:

* Все целочисленные поля транспортного протокола — **Big Endian**.
* VarInt/VarLong — стандартная minecraft-кодировка (little-endian base-128, см. A.3).
* `byte[]` — байтовая строка заданной длины.
* Термины MUST/SHOULD/MAY нормативные (RFC 2119).

---

# Часть A. Подмножество Minecraft Java Protocol

Реализуется минимально необходимое подмножество. Полный протокол не реализуется:
никаких чанков, сущностей, предметов, инвентарей и т.д. Неизвестные пакеты
игрового состояния **читаются и отбрасываются** на уровне кадров.

## A.1. Транспортный фрейм

Minecraft Java Protocol поверх TCP использует кадры:

```
[VarInt Length][VarInt Packet ID][...]
```

`Length` — количество байт, следующих за полем `Length`.
Максимальная длина кадра на сервере vanilla/Paper: **2 097 152 байта** (2 MiB);
превышение — разрыв соединения.

При включённой компрессии (Set Compression, threshold >= 0) кадр выглядит так:

```
[VarInt Length][VarInt DataLength][payload...]
```

* `DataLength == 0` → payload не сжат (используется, когда payload < threshold).
* `DataLength > 0`  → payload сжат **zlib** и после распаковки имеет размер `DataLength`.
* `packet ID` входит в payload, т.е. сжата и ID-поля.
* После получения Set Compression обе стороны MUST применять/ожидать компрессию
  для всех последующих пакетов.

Значение `DataLength` после распаковки MUST проверяться (распакованный размер не
более лимита пакета, иначе разрыв соединения) — защита от decompression bomb.

## A.2. Состояния соединения

```
Handshake ──(NextState=2)──> Login ──(Login Success)──> Play
```

Шифрование (Encryption Request) клиентом **не поддерживается**: ожидается сервер с
`online-mode=false`. Если сервер прислал Encryption Request (0x01 в Login),
клиент MUST прервать соединение с явной ошибкой «требуется шифрование /
online-mode сервер».

## A.3. VarInt

Стандартный Minecraft `VarInt`: base-128, varint для знакомого 32-битного целого,
максимум **5 байт**, группы бит в порядке **от младших к старшим**
(little-endian group order). Отличается от транспортного Big Endian порядка — это
нормально: VarInt — часть фрейминга Minecraft, все поля MTN — Big Endian.

`VarLong` — аналогично, до 10 байт (в данном подмножестве не используется).

## A.4. Handshake (клиент → сервер, состояние Handshake)

Packet ID `0x00`:

| Поле             | Тип      | Значение для нашего клиента                     |
|------------------|----------|--------------------------------------------------|
| Protocol Version | VarInt   | `763`                                            |
| Server Address   | String   | адрес из конфигурации (для Paper не значим)      |
| Server Port      | Unsigned Short (BE) | порт, по умолчанию `25565`            |
| Next State       | VarInt   | `2` (Login)                                      |

Значения Next State: `1` = Status, `2` = Login, `3` = Transfer. Поддерживается
только `2`. (Проверено эмпирически на Paper 1.20.1 build 196: при `1` сервер
переходит в статус-состояние и отбрасывает последующий Login Start.)

## A.5. Login (состояние Login)

### A.5.1. Login Start (клиент → сервер), Packet ID `0x00`

| Поле     | Тип              | Значение                                  |
|----------|------------------|--------------------------------------------|
| Username | String (≤16)     | транспортный логин (например `TunnelClient`) |
| UUID     | Boolean + UUID   | отсылается `false` (UUID отсутствует)      |

Формат строки Minecraft: `VarInt длина в байтах` + UTF-8 байты.

### A.5.2. Server → Client в Login

| ID   | Пакет               | Действие клиента |
|------|---------------------|-------------------|
| 0x00 | Disconnect          | ошибка, показать reason (JSON component string), закрыть сокет |
| 0x01 | Encryption Request  | **не поддерживается** → явная ошибка (A.2) |
| 0x02 | Login Success       | сохранить UUID/username, перейти в Play |
| 0x03 | Set Compression     | сохранить threshold, включить компрессию для последующих кадров |
| 0x04 | Login Plugin Request | ответить Login Plugin Response (success=true, пустые данные) |

Login Success: `UUID(16) + String username + VarInt count свойств` — свойства
итеративно пропускаются (структура: `String name + String value +
Optional<String> signature`, для offline-сервера массив пуст).

Порядок Success/Set Compression зависит от ядра; клиент MUST обрабатывать оба
пакета в любом порядке, включая «Compression до Success».

### A.5.3. Client → Server в Login

| ID   | Пакет                  | Использование |
|------|------------------------|----------------|
| 0x00 | Login Start            | отправка имени |
| 0x02 | Login Plugin Response  | ответ на Login Plugin Request: `VarInt message id + Boolean success(true) + (опц.) данные` |

Примечание: в 1.20.1 **нет** Login Acknowledged (пакет появился снова в 1.20.2).
Переход в Play выполняется сразу после Login Success.

## A.6. Play (игровое состояние) — используемые пакеты

### A.6.1. Clientbound (сервер → клиент)

| ID   | Пакет                | Поля                             | Реакция клиента |
|------|----------------------|-----------------------------------|------------------|
| 0x17 | Custom Payload       | `String channel + restBuffer data`| если channel == `minecrafttunnel:transport` — передать данные транспортному декодеру; иначе игнор |
| 0x23 | Keep Alive           | `Int64 keepAliveId`              | ответить serverbound 0x12 с тем же id |
| 0x3C | Position (teleport)  | `f64 x,y,z; f32 yaw,pitch; i8 flags; VarInt teleportId; ...` | ответить serverbound 0x00 `VarInt teleportId` |
| 0x1A | Disconnect (kick)    | `String reason (JSON component)` | завершить сеанс с диагностикой |
| —    | все остальные        | —                                  | прочитать кадр, пропустить содержимое |

### A.6.2. Serverbound (клиент → сервер)

| ID   | Пакет             | Поля                                  |
|------|-------------------|----------------------------------------|
| 0x0D | Custom Payload    | `String channel + byte[] data`         |
| 0x12 | Keep Alive        | `Int64 keepAliveId`                    |
| 0x00 | Teleport Confirm  | `VarInt teleportId`                    |

**Регистрация канала (обязательно).** Перед первой же MTN-передачей клиент
MUST отправить Custom Payload на канале `minecraft:register` с телом
`UTF-8(channel) + 0x00` (для нескольких каналов — несколько имён, разделённых
`0x00`). Paper 1.20.1 не отправляет server → client payload на канал, который
клиент не объявил, причём `Player#sendPluginMessage` имеет тип `void` — пакет
теряется молча, и на клиенте это выглядит как таймаут HELLO_ACK. Проверено на
build 196: без `minecraft:register` HELLO доходит, сервер формирует корректный
HELLO_ACK (в логе — «payload -> …»), но клиент его не получает.

### A.6.3. Таймауты

Сервер vanilla/Paper разрывает соединение, если от клиента нет пакетов ~15 секунд
(keepalive не ответили). Клиент MUST отвечать на Keep Alive немедленно
(в фоновом читере кадров, не дожидаясь действий пользователя).

---

# Часть B. Транспортный протокол MTN

Транспорт переносит бинарные сообщения между клиентом и плагином
`minecrafttunnel:transport`, инкапсулируясь в один или несколько Minecraft
Custom Payload.

Канал Custom Payload: **`minecrafttunnel:transport`** (NamespacedID, регистрация
на сервере — обязательна).

## B.1. Заголовок сообщения

Каждое транспортное сообщение MTN:

```
Offset  Size  Field            Описание
0       4     Magic            0x4D 0x54 0x4E 0x50  ("MTNP")
4       1     Protocol Version 0x01
5       1     Message Type     см. B.2
6       4     Sequence ID      uint32 BE, см. B.5
10      4     Payload Length   uint32 BE, длина поля Payload
14      N     Payload          произвольные байты (включая Auth Tag, см. B.6)
```

Размер заголовка: `HEADER_SIZE = 14`.

Ограничения:

* `MAX_TRANSPORT_MESSAGE = 16384` байт (Magic…Payload целиком, с учётом
  Auth Tag). Нарушение → ERROR(PAYLOAD_TOO_LARGE) и разрыв транспортного
  сеанса.
* `Payload Length` MUST точно соответствовать оставшимся байтам сообщения на
  уровне потока (B.4).
* `Protocol Version != 0x01` → ERROR(PROTOCOL_VERSION).
* Некорректный Magic → ERROR(INVALID_FORMAT) (если удалось прочитать заголовок
  в границах кадра), разрыв транспортного сеанса.

## B.2. Типы сообщений

| Код  | Тип         | Направление | Payload до Auth Tag            |
|------|-------------|-------------|---------------------------------|
| 0x01 | HELLO       | C → S       | keyId(16) ‖ clientNonce(16)     |
| 0x02 | HELLO_ACK   | S → C       | serverNonce(16) ‖ clientNonce(16) |
| 0x03 | PING        | C → S       | произвольные байты ( MAY быть пусто) |
| 0x04 | PONG        | S → C       | эхо payload соответствующего PING |
| 0x05 | DATA        | C ↔ S       | конверт фрагментации (B.7)      |
| 0x06 | ERROR       | S → C       | uint32 code ‖ UTF-8 text (≤512) |
| 0x07 | DISCONNECT  | C ↔ S       | uint32 code ‖ UTF-8 text (MAY пусто) |

Пустой payload допустим: `Payload Length = 32` (только Auth Tag).

## B.3. Жизненный цикл сеанса

```
TCP/Minecraft Login → Play → (клиент) HELLO → сервер проверяет PSK →
  валидно: HELLO_ACK, состояние ESTABLISHED
  невалидно: ERROR(AUTH_FAILED), состояние остаётся AWAIT_HELLO
… обмен PING/PONG, DATA (фрагментированными сообщениями) …
DISCONNECT → очистка состояния
```

Серверный плагин создаёт состояние для каждого игрока в `PlayerJoinEvent`.
До успешного HELLO принимаются только сообщения типа HELLO (остальные
игнорируются и логируются).

## B.4. Потоковая разборка (framing)

Один Minecraft Custom Payload MAY содержать **последовательность** из одного и
более сообщений MTN (конкатенация кадров). Получатель MUST:

1. Иметь буфер на направление; извлекать из payload заголовок (14 байт),
   читать `Payload Length`, ждать точное количество байт.
2. Не допускать «одно TCP/пакетное чтение = одно сообщение».
3. Если payload заканчивается внутри сообщения — остаток сохраняется до
   следующего Custom Payload; начало следующего сообщения читается только после
   полного разбора предыдущего.
4. `Payload Length > MAX_TRANSPORT_MESSAGE - 14` → сразу отбросить поток как
   некорректный (см. B.1).

## B.5. Sequence ID

* Каждый отправитель ведёт собственный счётчик: uint32, начиная с `1` (HELLO).
* Каждое следующее сообщение MUST иметь строго больший Sequence ID.
* Получатель хранит `lastSeq` на направление на соединение; сообщение с
  `seq <= lastSeq` отклоняется с ERROR(BAD_SEQUENCE).
* После разрыва TCP счётчик начинается заново — это безопасно, т.к. ключи
  сессии зависят от свежих nonce (B.6).

## B.6. Аутентификация и целостность (PSK + HMAC)

Модель: предварительно согласованный ключ (PSK, 32 байта). Пароль Minecraft /
offline-логин НЕ считается аутентификацией транспорта.

Обозначения: `HMAC(k, m)` = HMAC-SHA256; `HKDF` = RFC 5869 (extract+expand, SHA-256).

### Этап 1 — HELLO

* `keyId = HMAC(PSK, "MTN/KeyId")[0..16)`.
* `clientNonce` — 16 криптографически случайных байт.
* `tag = HMAC(PSK, Header ‖ keyId ‖ clientNonce)`.
* Payload = `keyId ‖ clientNonce ‖ tag`.

Сервер сверяет keyId и tag. Ошибка → ERROR(AUTH_FAILED) (без указания причины
из соображений безопасности, в лог сервера пишется подробно).

### Этап 2 — HELLO_ACK

* `serverNonce` — 16 случайных байт сервера.
* `tag = HMAC(PSK, Header ‖ serverNonce ‖ clientNonce)`.
* Payload = `serverNonce ‖ clientNonce ‖ tag`.

Клиент проверяет tag (взаимная аутентификация сервера) и эхо своего nonce.

### Этап 3 — производные ключи (после HELLO/HELLO_ACK)

```
PRK      = HKDF-Extract(salt = clientNonce ‖ serverNonce, ikm = PSK)
k_c2s    = HKDF-Expand(PRK, info = "MTN/v1/c2s", L = 32)
k_s2c    = HKDF-Expand(PRK, info = "MTN/v1/s2c", L = 32)
```

### Этап 4 — тег для всех сообщений после HELLO_ACK (PING, PONG, DATA, ERROR, DISCONNECT)

* Отправитель добавляет в конец payload `Auth Tag = 32` байта:

```
tag = HMAC(k_dir, Header ‖ payload_without_tag)
```

  где `k_dir` = `k_c2s` для сообщений клиент→сервер, `k_s2c` — сервер→клиент.
* Получатель проверяет tag до обработки сообщения.

### Защита от повтора (replay)

1. Тег привязан к ключам, unique на соединение (случайные nonces).
2. `seq` строго монотонен в каждом направлении (B.5).
3. Заголовок входит в HMAC → нельзя подменить тип/seq/length внутри сессии.
4. Повтор соединения требует нового HELLO с новым clientNonce.

Хранение секрета: сервер — файл `plugins/MinecraftTunnel/secret.key`
(base64, генерируется автоматически при первом старте) или переменная окружения
`MINECRAFTTUNNEL_SECRET`; клиент — `client.json` / переменная окружения.
**Секреты в исходном коде не хранятся.**

## B.7. Фрагментация DATA

Логическое сообщение (≤ `MAX_REASSEMBLED`, по умолчанию 1 MiB) делится на
фрагменты. Тело каждого сообщения DATA (до Auth Tag):

```
Offset  Size  Field
0       4     Message ID      uint32 BE (идентичен у всех фрагментов одного сообщения)
4       4     Fragment Index  uint32 BE, 0-based
8       4     Fragment Count  uint32 BE, >= 1
12      N     Fragment Body   байты (N ≤ MAX_FRAGMENT_BODY)
```

* `MAX_FRAGMENT_BODY` по умолчанию 8192 (настраивается, максимум —
  `MAX_TRANSPORT_MESSAGE - 14 - 12 - 32 = 16226`).
* Фрагменты могут приходить в любом порядке; получатель собирает bitmap.
* Дубликаты фрагментов (тот же index) отбрасываются (повтор уже покрыт B.5,
  дубль фрагмента в окне — мягкая ошибка).
* Неустойчивые состояния отбрасываются по таймауту 30 секунд
  (ERROR(FRAGMENT_TIMEOUT)).
* Ограничения приёмника: максимум 16 незавершённых сообщений одновременно;
  суммарный размер собираемого сообщения ≤ MAX_REASSEMBLED;
  `Fragment Count` проверяется при первом фрагменте;
  `Fragment Index < Fragment Count`.

Сервер по умолчанию выполняет **loopback** данных (получил DATA — отправил
обратно тем же содержимым тела фрагментов) — это упрощает интеграционный тест.
Поведение настраивается (`echo-data`, `forward-data`).

## B.8. Коды ERROR

| Код | Имя                        | Комментарий |
|-----|----------------------------|--------------|
| 0x01| PROTOCOL_VERSION           | неподдерживаемая версия |
| 0x02| INVALID_FORMAT             | magic/структура не распознаны |
| 0x03| PAYLOAD_TOO_LARGE          | превышен лимит сообщения |
| 0x04| AUTH_FAILED                | неверный keyId/HMAC |
| 0x05| BAD_SEQUENCE               | seq не монотонен |
| 0x06| RATE_LIMITED               | превышена частота сообщений |
| 0x07| NOT_AUTHENTICATED          | сообщение до HELLO_ACK |
| 0x08| UNKNOWN_TYPE               | неизвестный Message Type |
| 0x09| FRAGMENT_ERROR             | некорректная фрагментация |
| 0x0A| INTERNAL                   | внутренняя ошибка сервера |

## B.9. Ограничение частоты

На сервере для каждого игрока — token bucket: `capacity` (по умолчанию 128) и
`refill-per-second` (по умолчанию 128). Превышение → ERROR(RATE_LIMITED),
сообщение не обрабатывается. Защита от «затопления» плагина и основного потока.

## B.10. Таймауты и очистка

| Таймаут              | По умолчанию | Действие |
|----------------------|--------------|----------|
| HELLO после join     | 10 с         | сессия помечается неаутентифицированной, сообщения игнорируются |
| Простой сессии       | 300 с        | сброс состояния (оставаться в Play сервер не заставляет) |
| Фрагментный сборщик  | 30 с         | отбросить частичное сообщение |
| PING (клиент)        | 5 с          | фиксация ошибки измерения RTT |

## B.11. Примеры

HELLO с пустым PING после установления (seq=2, payload = 8 байт метки):

```
4D 54 4E 50 | 01 | 03 | 00 00 00 02 | 00 00 00 28 | <8 payload> ‖ <32 HMAC tag>
   magic    ver  type     seq            len=40
```

## B.12. Соответствие ограничениям Minecraft

* Custom Payload serverbound: без жёсткого лимита Bukkit (2 MiB пакет), но
  MTN-лимит 16 KiB соблюдается всегда.
* Custom Payload clientbound через Bukkit `sendPluginMessage`: payload ≤ 32767
  байт. MTN ≤ 16384 — безопасно.
* Размер MTN-сообщения 16 KiB больше порога сжатия (256) — сообщения будут
  сжиматься zlib; это штатно (A.1).

## B.13. Тест-векторы

Общие векторы для Java- и C#-реализаций лежат в
`protocol/test-vectors.json` и загружаются юнит-тестами обоих компонентов:

* кодирование/декодирование заголовка (все поля);
* HKDF-вывод ключей для фиксированных PSK/nonces;
* HMAC-теги для HELLO/HELLO_ACK/PING;
* реестр ошибок формата.

Взаимная проверка Java↔C# обязательна перед интеграционным тестом.
