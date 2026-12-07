move-up = Двигать вверх
move-down = Двигать вниз
remove-stage = Убрать этап
solver-interval-tooltip = Тиков между запусками этого этапа.
host-stage-removal-unavailable = Этот этап зарегистрировал хост, поэтому просмотрщик не может его убрать.
select-stage-description-settings = Выберите этап чтобы увидеть его описание и настройки.
every-stage-in-pipeline = Каждый встроенный этап в этой последовательности.
add-stage-placeholder = Добавить этап...
transport = Транспорт:
layout-euler = Эйлер
layout-legacy = Примитивный

catalog-solvers = Решатели каталога:
catalog-solvers-help = Решатели из загруженных сборок, которых нет в последовательности. Добавить ставит решатель в его объявленную позицию с его частотой. Мир записывает изменение, поэтому повтор добавит его в тот же тик.
catalog-solvers-all-added = Каждый решатель каталога в последовательности.
catalog-solver-before = Запускается перед { $stage }.
catalog-solver-after = Запускается после { $stage }.
catalog-solver-last = Запускается последним.
catalog-solver-runs-per-second = Запусков в секунду: { $rate }.
catalog-solver-interval =
    { $interval ->
        [one] Запускается каждый { $interval } тик.
        [few] Запускается каждые { $interval } тика.
        [many] Запускается каждые { $interval } тиков.
       *[other] Запускается каждые { $interval } тика.
    }
catalog-solver-every-tick = Запускается каждый тик.

solver-state = Состояние решателя
solver-state-help = Сохраняемые поля решателя. Изменения применяются на следующем тике, и мир записывает их как любое другое изменение.
solver-state-loading = Чтение состояния решателя...
solver-state-none = У этого этапа нет сохраняемых полей.

load-solvers-menu = Загрузить решатели...
load-solvers-title = Загрузить решатели
load-solvers-help = Загружает сборку решателей чтобы её решатели появились в каталоге.
load-solvers-unavailable = Эта сборка скомпилирована заранее (NativeAOT), поэтому не может загружать сборки решателей. Запустите JIT сборку, например архив релиза или dotnet run, чтобы использовать их.
load-solvers-description = Загрузите .dll с решателями Numos или папку с ними. Сборка выполняет код при загрузке и остаётся загруженной до выхода из просмотрщика. Загружайте только сборки которым доверяете.
load-solvers-browse-file = Выбрать файл...
load-solvers-browse-folder = Выбрать папку...
load-solvers-button = Загрузить
load-solvers-filter-name = Сборка .NET
load-solvers-loaded = Загружено.
load-solvers-failed = Не удалось загрузить каждую сборку.
