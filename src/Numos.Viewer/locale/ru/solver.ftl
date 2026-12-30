move-up = Двигать вверх
move-down = Двигать вниз
remove-stage = Убрать этап
host-stage-removal-unavailable = Этот этап зарегистрировал хост, поэтому просмотрщик не может его убрать.
every-stage-in-pipeline = Каждый встроенный этап в этой последовательности.
add-stage-placeholder = Добавить этап...
transport = Транспорт:
layout-euler = Эйлер
layout-legacy = Примитивный

catalog-solvers = Решатели каталога:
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
solver-state-loading = Чтение состояния решателя...
solver-state-none = У этого этапа нет сохраняемых полей.

load-solvers-menu = Загрузить решатели...
load-solvers-title = Загрузить решатели
load-solvers-unavailable = Эта сборка скомпилирована заранее (NativeAOT), поэтому не может загружать сборки решателей. Запустите JIT сборку, например архив релиза или dotnet run, чтобы использовать их.
load-solvers-browse-file = Выбрать файл...
load-solvers-browse-folder = Выбрать папку...
load-solvers-button = Загрузить
load-solvers-filter-name = Сборка .NET
