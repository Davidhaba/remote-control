# Remote Control 2 — браузер + нативний Windows-хост

Керування Windows 10/11 x64 із браузера. Новий хост написаний на C#/.NET 10, а захоплення та H.264-кодування виконує нативний FFmpeg. Relay на Python публікує сторінку й узгоджує підключення; відео, звук і команди йдуть через WebRTC.

## Запуск готової збірки

1. Запустіть **оновлений** relay:

   ```powershell
   python -m venv .venv
   .\.venv\Scripts\python.exe -m pip install -r requirements_web_server.txt
   .\.venv\Scripts\python.exe web_server.py
   ```

2. На ПК, яким потрібно керувати, розпакуйте `release/RemoteControlHost.zip` і відкрийте EXE в папці `RemoteControlHost`, наприклад `RemoteControlHost_v2.0.0_b017_win64.exe`. Залиште `ffmpeg.exe` поруч. Стандартна адреса relay — `https://remote-control-ee7w.onrender.com`: у запиті адреси натисніть Enter, щоб використати її. Для локального тесту введіть `http://localhost:5000`. Пароль має містити щонайменше 8 символів.

3. У браузері відкрийте адресу цього relay, виберіть ПК та введіть пароль. У панелі Controls доступні якість, FPS, бітрейт, звук та виміряна статистика. Звук увімкніть кнопкою **System audio: Off**.

Python та окремий .NET runtime на керованому ПК не потрібні: portable-збірка містить runtime і FFmpeg. Для зупинки натисніть Ctrl+C у хості або закрийте його вікно. EXE підписаний самопідписаним сертифікатом `Remote Control Server`; його встановлення необов'язкове. У вікні **How to start** доступні завантаження ZIP, сертифіката та пояснення встановлення. Самопідпис не гарантує відсутності попереджень SmartScreen або антивіруса.

Приклад запуску проти власного опублікованого relay:

```powershell
.\RemoteControlHost_v2.0.0_b017_win64.exe --relay https://your-relay.example --id office-pc
```

Адреса вище — приклад. Нова версія потребує одночасного оновлення хоста, relay і сторінки. Старий Python-хост і раніше опублікований relay несумісні з новим протоколом. Ця робота не розгортає сервер у хмарі автоматично.

## Що змінилося

- Екран передається справжнім H.264-відеотреком. JPEG, Base64 та черга зображень у каналі керування прибрані.
- Desktop Duplication, GPU-масштабування та NVENC / QSV / AMF / апаратний Media Foundation із реальною перевіркою запуску. Є резервний x264.
- Окремий ненадійний канал для найновіших координат миші й надійний канал для клавіш/кнопок. Застарілі рухи не накопичуються.
- Фізичні клавіші через SendInput, утримання модифікаторів, перетягування, Unicode-текст, сенсорне керування й автоматичне відпускання клавіш.
- Системний звук WASAPI → Opus, адаптація бітрейту, NACK-відновлення втрачених пакетів, обмежені буфери та повтори.
- FPS декодера, фактичний трафік, RTT, втрати, джитер і затримка відеобуфера показуються за статистикою браузера.
- Relay перевіряє власника сокета та унікальний ідентифікатор сесії. Паролі хостів не зберігаються в історії браузера. Стандартна ICE-конфігурація містить Google STUN та надані власником Metered STUN/TURN.

## Збірка та діагностика

Для збірки потрібні .NET 10 SDK, Python 3.13+ і FFmpeg для Windows із `ddagrab`. Python тут лише запускає збірку.

```powershell
python build.py
# Або вкажіть FFmpeg явно:
python build.py --ffmpeg C:\Tools\ffmpeg\bin\ffmpeg.exe
```

Результат: `release/RemoteControlHost/RemoteControlHost_v2.0.0_bNNN_win64.exe`, `release/RemoteControlHost.zip` та `release/RemoteControlCertificate.crt`. Номер береться з `release/build_number.txt` і збільшується на 1; нове значення зберігається лише після успішної публікації локального релізу. При значенні `16` наступний файл матиме `b017`, а FileVersion/ProductVersion — `2.0.0.17`. Поле OriginalFilename містить повну назву EXE. Одночасна друга збірка блокується, щоб уникнути однакових номерів.

Підпис SHA256 використовує приватний ключ у `Cert:\CurrentUser\My`, що відповідає наявному `release/RemoteControlCertificate.crt`. Якщо CRT ще немає, збірка шукає чинний сертифікат `CN=Remote Control Server` або створює самопідписаний сертифікат. Якщо наявний CRT не має приватного ключа чи прострочений, збірка зупиняється. Для свідомої заміни задайте `$env:RC_SIGNING_THUMBPRINT = 'ВІДБИТОК_ІНШОГО_СЕРТИФІКАТА'` і після збірки оновіть CRT у GitHub Release. Приватний ключ не експортується; сховища довірених сертифікатів автоматично не змінюються. Сервер часових позначок не використовується: чинність підпису залежить від строку дії сертифіката.

ZIP містить EXE хоста, `ffmpeg.exe`, короткий `README.txt`, ліцензію програми та повідомлення про ліцензії залежностей. Технічні docs, `.nuspec`, JSON-звіти й допоміжний CMD не пакуються. FFmpeg потрібний для захоплення й кодування екрана. `remote_host.py` автоматично знаходить EXE з найбільшим номером версії/збірки.

Сайт перенаправляє завантаження на GitHub Releases. Завантажте ZIP як `RemoteControlHost.zip` до релізу з тегом `latest`, а публічний CRT як `RemoteControlCertificate.crt` до релізу з тегом `certificate`. Збірка не завантажує файли на GitHub автоматично. Посилання можна змінити через `RTC_HOST_DOWNLOAD_URL` та `RTC_CERTIFICATE_DOWNLOAD_URL`; докладніше — [docs/relay.md](docs/relay.md).

```powershell
python remote_host.py --diagnose
python remote_host.py --help
```

`--diagnose` перевіряє захоплення та кодеки локально без підключення до relay і без запису екрана. За потреби виберіть `--encoder mf`, `--encoder nvenc`, `--encoder qsv`, `--encoder amf` або `--encoder software`. Доступні `--fps 15|30|60`, `--bitrate 8000`, `--no-audio`, `--ffmpeg PATH`.

Для запуску без діалогу передайте адресу через `--relay`, а пароль — через змінну `RC_PASSWORD` або `--password-env NAME`. Не зберігайте пароль у репозиторії. Для зовнішнього relay потрібен HTTPS; `--allow-insecure` призначений лише для свідомого тестування довіреної локальної мережі.

## Інтернет і TURN

За замовчуванням налаштовано два Google STUN, Metered STUN та чотири Metered TURN URL (UDP, TCP, TLS) з наданими власником обліковими даними. STUN допомагає прямому з'єднанню; TURN ретранслює зашифрований WebRTC-трафік, якщо пряме з'єднання неможливе. Працездатність Metered залежить від чинності облікових даних і квоти сервісу. `RTC_ICE_SERVERS` замінює весь список, а `RTC_TURN_URLS` додає власні TURN-сервери. Повний опис: [docs/relay.md](docs/relay.md).

Relay зберігає стан у пам'яті: потрібен **один процес/replica**. Relay отримує пароль під час автентифікації, тому використовуйте довірений сервер. Перезапуск relay завершує сесії. Для постійного хостингу не використовуйте dev-сервер Flask.

## Перевірки

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests -p test_relay.py -v
python tests/test_frontend.py
dotnet run --project native/RemoteControlHost.MediaTests -c Release -- --video-smoke --audio-smoke
```

Повний тест із реальним Chrome (потрібен `websocket-client` у тестовому Python-середовищі):

```powershell
dotnet build native/RemoteControlHost -c Release
.\.venv\Scripts\python.exe -m pip install -r requirements_test.txt
.\.venv\Scripts\python.exe tests/test_e2e.py
.\.venv\Scripts\python.exe tests/test_e2e.py --loss --audio
```

Тест використовує синтетичний екран і вимикає введення у Windows. Він перевіряє декодування H.264 у браузері, підтвердження команд, зміну параметрів, паузу й повторне підключення. `--loss` додає контрольовані втрати пакетів. Звіти зберігаються в `.build/`.

Ця версія підтримує один дисплей і одного контролера. UAC, екран блокування та вікна з вищими привілеями залишаються обмеженнями Windows. Перемикання параметрів кодека може коротко зупиняти відео. FPS і затримки залежать від драйверів, навантаження й мережі; RTT не дорівнює затримці «введення—екран». Порівняльного вимірювання з Chrome Remote Desktop не проведено.

Докладніше про тракт, перевірки й ліцензії залежностей: [docs/architecture.md](docs/architecture.md).

Фактичні результати локальних тестів 720p/60 FPS і відновлення пакетів: [docs/validation.md](docs/validation.md).
