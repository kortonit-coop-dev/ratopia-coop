# 👑 Ratopia Co-op Mod — Ратопия Кооп (Мультиплеер на 2 игроков)

[![Target Game](https://img.shields.io/badge/Game-Ratopia-orange.svg)](https://store.steampowered.com/app/2244130/Ratopia/)
[![Engine](https://img.shields.io/badge/Unity-2021.3.21f1-blue.svg)](https://unity.com/)
[![Mod Framework](https://img.shields.io/badge/BepInEx-5.4.23.2-yellow.svg)](https://github.com/BepInEx/BepInEx)
[![Patching](https://img.shields.io/badge/HarmonyX-2.10-red.svg)](https://github.com/BepInEx/HarmonyX)
[![Networking](https://img.shields.io/badge/Transport-LiteNetLib_2.1.4-brightgreen.svg)](https://github.com/RevenantX/LiteNetLib)
[![License](https://img.shields.io/badge/License-MIT-lightgrey.svg)](LICENSE)

**Ратопия Кооп (Ratopia Co-op Mod)** — кооперативный мультиплеерный мод на **2 игроков** для градостроительной стратегии на выживание **Ратопия (Ratopia)** от Cassel Games.

Мод позволяет играть в **Ратопию по сети (вдвоём)** в реальном времени — по локальной сети (LAN), через **Radmin VPN / Hamachi / ZeroTier / Tailscale** или по прямому IP (UDP порт `7777`): с двумя независимыми Королевами, синхронизацией колонии, жителей, стройки, раскопок, предметов, хранилищ, животных, экономики и дерева исследований.

🌐 **Страница проекта и быстрая загрузка:** https://kortonit-coop-dev.github.io/ratopia-coop/

## [v1.3.1 — обновление безопасности](https://github.com/kortonit-coop-dev/ratopia-coop/releases/tag/v1.3.1)

Версия 1.3.1 исправляет сетевую обработку данных в финальной ветке мода. Город и законы передаются без `BinaryFormatter`. Клиент проверяет размер и структуру данных. Формат местных сохранений игры остался прежним. Проверили обмен между двумя локальными копиями игры и преобразование данных 41 сохранения. Дальнейшие обновления будут выходить только по баг-репортам.

**Оба игрока должны обновить RatopiaCoop и RatopiaUnitBrain до 1.3.1.** Сетевой протокол изменился. Если BepInEx уже установлен, закройте игру и распакуйте [Plugins-Only](https://github.com/kortonit-coop-dev/ratopia-coop/releases/download/v1.3.1/RatopiaCoop-Plugins-Only-v1.3.1.zip) рядом с `Ratopia.exe` с заменой файлов.

### Изменения в 1.3.0 Final

- Второй игрок может управлять очередью исследований. Повторный запрос больше не расходует очки дважды.
- Хост передаёт объёмы воды, состояние разрушаемых объектов, потребности жителей и налоги по отдельным законам.
- При отключении напарника хост сохраняет его последний подтверждённый прогресс и оставляет переносимые ресурсы в мире.
- Исправлены ошибки при передаче сохранения, назначении работников, доставке ресурсов и повторной загрузке мира.

В [таблице из 35 пунктов](docs/v1.3.0.md) указано, что проверено в двух локальных копиях игры и какие сценарии требуют проверки в обычной игре.

Нашли рассинхронизацию или вылет? Откройте [GitHub Issue](https://github.com/kortonit-coop-dev/ratopia-coop/issues/new) или напишите в [Bugs на Nexus Mods](https://www.nexusmods.com/ratopia/mods/169?tab=bugs). Укажите версии игры и мода, действия обоих игроков и различия между экранами. По возможности приложите `BepInEx/LogOutput.log` с обоих ПК, предварительно удалив личные данные.

---

## 🌟 Основные возможности

- **Две независимые Королевы:**
  - Хост управляет Королевой 1 (ID `777`), клиент управляет Королевой 2 (ID `778`).
  - У каждого игрока собственный интерфейс, прокачка навыков, инвентарь, оружие, боёвка и анимации Spine 2D.
  - Реализована механика возрождения: если один из игроков пал, второй может подойти и поднять союзника.
- **Модульная архитектура с библиотекой `RatopiaUnitBrain`:**
  - Хост управляет ИИ юнитов и передаёт клиенту маршруты и действия.
  - Клиент сглаживает движение между точками маршрута в режиме `RemotePuppet`.
  - Синхронизация жителей, стражей, боевых дронов, роботов-помощников, врагов и диких животных.
- **Синхронизация мира, предметов и строительства:**
  - Раскопки и добыча ресурсов в реальном времени.
  - Синхронизация рамок выделения игрока (`MiningBox`: копка, сбор, снос).
  - Совместная разметка чертежей зданий, перенос ресурсов в чертежи и завершение строительства.
  - Синхронизация предметов на полу и в хранилищах (подбор, выброс, забор и складывание ресурсов).
- **Экономика, исследования, время и чат:**
  - Синхронизация казны, костяных медалей, очков исследований и уровня процветания.
  - Разблокировка технологий в древе исследований, игровое время и пауза синхронизируются с хостом.
- **Сетевой стек и удобное лобби:**
  - Высокопроизводительный UDP-транспорт на базе **LiteNetLib** (порт `7777`).
  - Автоматический поиск хоста в локальной сети (LAN Broadcast Discovery).
  - Внутриигровое меню (клавиша **F9**), чат (клавиша **Enter**), плашка статуса подключения.
  - Передача живого сейва хоста клиенту при подключении (стриминг архива чанками по 16 КБ с мгновенной распаковкой и бесшовным входом).

---

## 🏗 Архитектура проекта

Проект разделён на два взаимосвязанных решения:

```
ratopia-coop/
├── unitbrain/                # Библиотека прямого управления ИИ (RatopiaUnitBrain.dll)
│   ├── Data/                 # Сетевые ID юнитов, снимки состояний, дескрипторы задач
│   ├── Registry/             # Реестр O(1) всех GameUnit и AnimalBody в мире
│   ├── Sensor/               # Сенсоры хоста (перехват маршрутов A*, задач, урона, рюкзака)
│   └── Puppeteer/            # Движок марионеток клиента (подавление локального ИИ, сглаживание)
│
└── coop/                     # Основной мод кооператива (RatopiaCoop.dll)
    ├── Network/              # LiteNetLib менеджер, сокеты, бинарные пакеты (PacketType)
    ├── Sync/                 # Подсистемы синхронизации (Королевы, Мир, Жители, Предметы, Сейвы, Экономика, Чат)
    ├── Patches/              # Harmony-патчи (T_Queen, TileMgr, MiningBox, Research, Steam)
    └── UI/                   # Внутриигровой IMGUI-интерфейс (F9 лобби, чат, баннер)
```

---

## 🎮 Управление в кооперативе

| Клавиша | Действие |
|---|---|
| **F9** | Открыть / закрыть меню мультиплеера (хост, подключение, поиск LAN) |
| **Enter** | Открыть чат / отправить сообщение (блокирует ввод игры во время набора) |
| **E / Взаимодействие** | Возродить павшего напарника при приближении |

---

## 📥 Установка и запуск (как играть в Ратопию по сети)

### Варианты архивов в [Releases](https://github.com/kortonit-coop-dev/ratopia-coop/releases)
1. **`RatopiaCoop-Installer-v1.3.1.exe`** — установщик для Windows x64. Выберите папку с `Ratopia.exe`.
2. **`RatopiaCoop-Full-BepInEx-v1.3.1.zip`** — полная сборка с BepInEx 5.4.23.2 x64 для ручной установки на чистую игру.
3. **`RatopiaCoop-Plugins-Only-v1.3.1.zip`** — оба плагина и LiteNetLib для обновления при установленном BepInEx 5.4.x x64.
4. **`RatopiaCoop-Only-v1.3.1.zip`** — основной мод с LiteNetLib. Требует отдельной установки RatopiaUnitBrain 1.3.1.
5. **`RatopiaUnitBrain-Only-v1.3.1.zip`** — библиотека для разработчиков. Для совместной игры потребуется и RatopiaCoop 1.3.1.

### Пошаговая инструкция
1. Закройте игру на обоих ПК и скачайте нужный файл со страницы [релиза](https://github.com/kortonit-coop-dev/ratopia-coop/releases/tag/v1.3.1).
2. Запустите установщик или распакуйте архив в папку с `Ratopia.exe`. Проверьте расположение файлов.
   ```
   Ratopia/
   ├── winhttp.dll
   ├── doorstop_config.ini
   └── BepInEx/
       └── plugins/
           ├── RatopiaUnitBrain/
           │   └── RatopiaUnitBrain.dll
           └── RatopiaCoop/
               ├── RatopiaCoop.dll
               └── LiteNetLib.dll
   ```
3. Запустите игру (должна быть установлена **Ratopia** для ПК и **BepInEx 5.4.23.2 x64**). В игре по нажатию **F9** откроется меню мультиплеера.
4. **Хост:** Создайте или загрузите мир → нажмите **F9** → **«Start Server (Host)»**.
5. **Клиент:** В главном меню нажмите **F9** → найдите сервер через **«Find LAN Servers»** или введите IP хоста (например, из Radmin VPN / Hamachi) и нажмите **«Connect»**. Мир автоматически загрузится с хоста!

---

## 🛠 Сборка из исходного кода

Для компиляции требуется [.NET SDK 6.0+](https://dotnet.microsoft.com/download). Папка игры с BepInEx 5 должна находиться в `Ratopia/` рядом с `coop/` и `unitbrain/`. При сборке DLL автоматически копируются в `Ratopia/BepInEx/plugins/`.

```powershell
# 1. Клонировать репозиторий
git clone https://github.com/kortonit-coop-dev/ratopia-coop.git
cd ratopia-coop

# 2. Собрать библиотеку UnitBrain
dotnet build unitbrain/RatopiaUnitBrain.csproj

# 3. Собрать мод RatopiaCoop
dotnet build coop/RatopiaCoop.csproj
```

*Зависимости игры автоматически подтягиваются из локальной папки `../Ratopia/Ratopia_Data/Managed/`.*

---

## 🌍 English Overview (Ratopia Multiplayer / LAN Co-op Mod)

**Ratopia Co-op Mod** adds real-time **2-player co-op multiplayer** to **Ratopia** over LAN or VPN tools (Radmin VPN, Hamachi, Tailscale) using UDP port `7777` via **LiteNetLib** and **BepInEx 5**.

- **Two Independent Queens:** Host (`777`) & Client (`778`) with separate inventories, combat, Spine animations, and ally revive.
- **Host-Authoritative Simulation (`RatopiaUnitBrain`):** Citizens, guards, drones, enemies, and wildlife run AI on the host and interpolate smoothly on the client (`RemotePuppet` mode).
- **Shared Colony:** Synchronized tile mining, `MiningBox` selection orders, blueprints, buildings, ground items, storages, treasury, tech research tree, game clock/pause, live save transfer, and in-game chat (`F9` lobby, `Enter` chat).
- **Security update.** Version 1.3.1 removes `BinaryFormatter` from world and policy transfers. The local save format is unchanged. Future updates will only address [reported bugs](https://github.com/kortonit-coop-dev/ratopia-coop/issues/new).
- **Download.** Both players need RatopiaCoop and RatopiaUnitBrain 1.3.1. Get `RatopiaCoop-Full-BepInEx-v1.3.1.zip` for a clean install or `RatopiaCoop-Plugins-Only-v1.3.1.zip` for an existing BepInEx 5.4.x x64 setup from [Releases](https://github.com/kortonit-coop-dev/ratopia-coop/releases/tag/v1.3.1). Close the game and extract next to `Ratopia.exe`.

---

## 📄 Лицензия
В разработке и тестировании версии 1.3.1 помогал OpenAI Codex (GPT-6).

Проект распространяется под лицензией MIT. Подробнее см. в файле [LICENSE](LICENSE).  
*Ratopia является собственностью Cassel Games. Мод и релизные сборки не содержат оригинальных бинарных файлов или ассетов игры.*
