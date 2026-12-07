СТРУКТУРА ФАЙЛОВ И БАТНИКОВ ZAPRET FK CLI
========================================

[Корень]
  ZapretFK.bat         Главный запуск консольного интерфейса (меню и настройки)
  zfk-cli-config.json  Сохранённые настройки (стратегия, фильтры, порт прокси)

[scripts\] — Быстрые сервисные батники (без входа в меню)
  zapret-start.bat     Запустить обход в фоне с выбранной в конфиге стратегией
  zapret-stop.bat      Остановить winws.exe, службу zapret и драйвер WinDivert
  tg-proxy-start.bat   Запустить фоновую службу Telegram Прокси
  tg-proxy-stop.bat    Остановить фоновую службу Telegram Прокси
  status.bat           Показать статус всех служб, драйвера и порта прокси

[strategies\] — Отдельные батники стратегий
  general*.bat         Ручной запуск конкретной стратегии напрямую (для тестов
                       или работы через ярлык без консольного меню)

[lists\] — Списки доменов и IP
  list-general-user.txt   Свои сайты для обхода
  list-exclude-user.txt   Свои сайты-исключения
  ipset-exclude-user.txt  Свои IP-исключения
  list-general.txt / ipset-all.txt  Общие базы Flowseal

[data\], [lua\], [bin\], [app\]
  data\                База стратегий flowseal-strategies.json
  lua\                 Lua-скрипты Flowseal 2.0 / zapret2 (blobs, antidpi, wssize)
  bin\                 Движки winws2.exe / winws.exe, драйвер WinDivert и fake-пакеты
  app\                 Исполняемый файл Zapret FK CLI (не удалять)
