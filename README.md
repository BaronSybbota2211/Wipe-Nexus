<p align="center">
  <img src="src/RustCompanion.App/Resources/wipe-nexus-logo.png" alt="Wipe Nexus" width="420">
</p>

<h1 align="center">Wipe Nexus</h1>

<p align="center"><b>All-in-One Toolkit for Rust</b><br>Monitor • Control • Survive</p>

<p align="center">
  <a href="https://github.com/BaronSybbota2211/Wipe-Nexus/releases">Релизы</a> ·
  <a href="docs/RELEASES.md">Выпуск обновлений</a> ·
  <a href="docs/BRAND.md">Фирменный стиль</a>
</p>

Wipe Nexus — Windows-приложение (WPF, .NET 10) для игроков Rust: мониторинг серверов и игроков, события и таймеры, Rust+, умные устройства и собственный Rust-сервер в одном окне. **Не читает память игры, не внедряется в процесс Rust, не обходит EAC.**

**Версия: 1.31.0** (нумерация Wipe Nexus начинается с 1.31.0; следующая версия — 1.31.1; единый источник версии — `Directory.Build.props`).

> Проект ранее назывался **Rust Companion**. Настройки и данные сохраняются: приложение продолжает использовать папку `%LOCALAPPDATA%\RustCompanion`, а файл программы по-прежнему называется `RustCompanion.exe` (так его находят установленные версии и Updater).

## Установка и обновление
**Из релиза.** Скачайте архив `RustCompanion-<версия>-win-x64.zip` со страницы [Releases](https://github.com/BaronSybbota2211/Wipe-Nexus/releases), распакуйте в любую папку и запустите `RustCompanion.exe` (в окне и на ярлыке программа называется Wipe Nexus).

**Из исходников (Windows, .NET 10 SDK).** Запустите `setup.cmd`: restore → сборка → тесты → `publish\RustCompanion.exe` → установка в `%LOCALAPPDATA%\Programs\RustCompanion` → ярлыки «Wipe Nexus» на рабочем столе и в меню «Пуск» (с иконкой программы `app.ico`; лог — `setup.log`). Повторный запуск обновляет существующие ярлыки, а не создаёт дубликаты; старые ярлыки «Rust Companion» заменяются. Отдельного MSI/MSIX-установщика нет, поэтому запись в «Установленных приложениях» Windows не создаётся. Перед запуском закройте приложение. Вручную:

    dotnet restore RustCompanion.slnx
    dotnet build RustCompanion.slnx -c Release
    dotnet test tests/RustCompanion.Tests/RustCompanion.Tests.csproj -c Release
    dotnet run --project src/RustCompanion.App/RustCompanion.App.csproj

**Обновление.** Раздел «О программе» → «Проверить обновление» → «Установить обновление» (запускает `Updater.exe`: скачивает релиз из GitHub Releases, проверяет SHA-256, закрывает программу, заменяет файлы с откатом при ошибке и запускает новую версию; ярлыки перенаправляются на новую версию). Подробности и порядок публикации релиза — в [docs/RELEASES.md](docs/RELEASES.md).

Данные: `%LOCALAPPDATA%\RustCompanion` (companion.db, logs, secrets) — не затрагиваются обновлением. Версии NuGet-пакетов заданы без проверки — при ошибке restore обновите их.
Проект собирается .NET 10 SDK; на Linux для восстановления/сборки WPF добавьте `-p:EnableWindowsTargeting=true`. Запуск приложения требует Windows.

## Что есть
- **Поиск сервера Rust** (Steam server browser / мастер-сервер Valve) с выпадающим списком, командой `net.connect`, списком игроков по прямым запросам Steam A2S и локальной историей наблюдений (расчётное, не точное время); **горячие клавиши** для отметок событий; **оверлей-HUD** (`docs/SERVER_BROWSER_HOTKEYS_OVERLAY.md`).
- **Мониторинг** — одна вкладка с боковой навигацией вместо россыпи отдельных: *Обзор* (ближайшие события по времени, сводные карточки, обратный отсчёт), *Таймеры* (ручные таймеры РТ, Deep Sea, вертолёта, Bradley; интервалы — ваши, помечены как оценка), *Респавн РТ* (36 РТ, отслеживание конкретного РТ, прогноз по интервалу между нажатиями, `docs/MONUMENTS.md`), *Игровые события* (Чинук, вертолёт, Bradley — появление и «после уничтожения» отдельно, грузовой корабль, аэрдроп; прогноз по медиане интервалов только при достаточных данных), *Контейнеры* (15 минут, предупреждение на 14-й минуте), *Гниение* (оценка по HP). Все таймеры и прогнозы считаются в фоне и не зависят от открытой вкладки; «Наблюдение за игроками» остаётся отдельной вкладкой. Подробнее: `docs/MONITORING_TAB.md`.
- **Уведомления** — у каждого события свои переключатели «Оверлей» / «Windows» (по умолчанию всё выключено); оверлей поверх игры. Входы и выходы наблюдаемых игроков доставляются через очередь с повторами и журналом доставки (`docs/WATCH_NOTIFICATIONS.md`).
- **Наблюдение за игроками** — круглые аватары с цветным кольцом и бейджем статуса («В сети» — синий, «Другой сервер» — жёлтый, «На сервере» — зелёный), раскрывающаяся карточка с часами в Rust, последним запуском и текущим сервером (только по подтверждённым данным Steam).
- **Настройки** — центр из девяти разделов с объяснениями («что это, нужно ли, что будет без него»), обзор готовности и мастер первоначальной настройки (`docs/SETTINGS_CENTER.md`).
- Серверы (Steam Query), Steam-профили, наблюдение за игроками (Steam Query, без сторонних сервисов), Telegram/Discord, экспорт/импорт, резервная копия БД, диагностика.

Подробности: `docs/NOTIFICATIONS_AND_FORECASTS.md`, `docs/WATCH_NOTIFICATIONS.md`, `docs/MONITORING_TAB.md`, `docs/SETTINGS_CENTER.md`, `docs/PLAYER_MONITORING.md`, `docs/DATA_SOURCES.md`, `docs/SECURITY.md`.

## О программе
Версия, дата обновления, источники данных, контакты автора (Барон Суббота, Telegram @Gigibon) и ссылка на добровольное пожертвование — в разделе «О программе» (`ViewModels/About.cs`: `AppInfo`; версия задаётся в `RustCompanion.App.csproj`).

## Структура
`RustCompanion.Core` (логика, БД, клиенты — без UI), `RustCompanion.App` (WPF/MVVM, трей, оверлей, DPAPI), `tests` (xUnit для Core).

## Не реализовано
Планировщик стабильности построек, RCON, автозапуск, глобальная горячая клавиша оверлея, установщик. Rust+ и командный чат реализованы; ограничения описаны в `docs/RUSTPLUS.md`.


## Объединённая сборка
A2S-сборка + Rust+ (вкладки «Rust+» и «Rust+ Устройства»), без BattleMetrics. Подробности, ограничения и чек-лист проверки — в [docs/MERGE_NOTES.md](docs/MERGE_NOTES.md) и [docs/RUSTPLUS.md](docs/RUSTPLUS.md).
