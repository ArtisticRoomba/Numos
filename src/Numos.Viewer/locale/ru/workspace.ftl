no-simulation-loaded = Симуляция сейчас не загружена.

simulation-viewer-title = Numos Simulation Viewer

slice-viewport-title = Срез симуляции 2D
viewport-3d-title = { $name } 3D
viewport-3d-title-active = { $name } 3D (Активная)
start-page-title = Начало
pane-no-project = Проект не открыт.
pane-no-simulation = Нет активной симуляции.
toolbar-new-tooltip = Новая симуляция
toolbar-open-tooltip = Открыть файл повтора
toolbar-save-tooltip = Сохранить повтор в файл
toolbar-tick = ТИК
toolbar-no-value = -
toolbar-messages-tooltip = Показать или скрыть Сообщения / Логи
toolbar-realtime = СКОРОСТЬ
toolbar-realtime-tooltip = Секунды симуляции за секунду реального времени. Ниже 1x тики идут дольше реального времени, и симуляция отстаёт.
toolbar-busy-advance = Шаг
toolbar-busy-seek = Перемотка
toolbar-busy-load-replay = Загрузка повтора
toolbar-busy-branch = Смена ветви
toolbar-busy-other = Выполняется
layout-reset-menu = Сбросить макет...
layout-reset-title = Сброс макета
layout-reset-confirmation = Каждая панель вернётся на своё место по умолчанию, а закрытые панели откроются снова. Текущая расстановка будет потеряна.
layout-reset-confirm = Сбросить макет

legend-pane-title = Легенда

# Standalone gas mixtures.

tree-kind-mixtures = Смеси
tree-kind-mixture = Смесь
tree-mixture = Смесь { $number }
tree-menu-add-mixture = Добавить смесь...
tree-menu-ignite-mixture-tooltip = Поджигает при { $temperature } в объёме { $volume }. Значения берутся из группы «Поджечь» в свойствах смеси.

mixtures-none = В мире нет отдельных смесей.
mixtures-new = Новая смесь
mixtures-create = Создать Смесь
mixtures-create-tooltip = Добавляет пустую смесь в пул смесей мира. Смесь обновляется вместе с сетками, а таймлайн её записывает.
mixtures-column-mixture = Смесь
mixtures-column-volume = Объём
mixture-volume-field = Объём (m³)
mixture-edit-group = Изменить
mixture-set = Задать
mixture-revert = Сбросить
mixture-amount-field = Количество (моль)
mixture-add-gas = Добавить Газ
mixture-add-gas-tooltip = Добавляет количество при заданной температуре. Температура смеси становится средней, взвешенной по теплоёмкости.
mixture-set-amount = Задать Количество
mixture-set-amount-tooltip = Задаёт количество этого газа и сохраняет температуру смеси. 0 моль удаляет газ.
mixture-fill-group = Заполнить по реакции
mixture-no-reactions = Реакции не настроены.
mixture-reaction-field = Реакция
mixture-extent-field = Глубина реакции (моль)
mixture-extent-tooltip = Сколько молей реакции подготовить. Каждый входной газ получает свой коэффициент, умноженный на глубину реакции. Другие газы и температура остаются.
mixture-fill = Заполнить
mixture-ignite-group = Поджечь
mixture-ignite = Поджечь
mixture-ignite-tooltip = Добавляет источник воспламенения, который действует до следующего прохода gas-reactions. Реакции, которым нужно воспламенение, могут начаться в этом проходе. Проход ограничивает объём источника объёмом смеси.
mixture-release = Освободить Смесь

mixture-volume-invalid = Объём должен быть конечным числом больше 0 m³.
mixture-temperature-invalid = Температура должна быть конечным числом не меньше 0 K.
mixture-gas-invalid = Выберите зарегистрированный газ.
mixture-add-amount-invalid = Для «Добавить Газ» нужно конечное количество больше 0 моль.
mixture-set-amount-invalid = Количество должно быть конечным числом не меньше 0 моль.
mixture-reaction-invalid = Выберите настроенную реакцию.
mixture-extent-invalid = Глубина реакции должна быть конечным числом не меньше 0 моль.

message-mixture-created = Создана смесь { $number }.
message-mixture-create-failed = Не удалось создать смесь: { $message }
message-mixture-volume-set = Объём задан: { $volume }.
message-mixture-temperature-set = Температура задана: { $temperature }.
message-mixture-gas-added = Добавлено { $amount } газа { $gas } при { $temperature }.
message-mixture-gas-set = Количество газа { $gas } задано: { $amount }.
message-mixture-cleared = Из смеси удалены все газы.
message-mixture-filled = Заданы входные газы реакции { $equation } для { $extent } реакции.
message-mixture-ignited = Добавлен источник воспламенения: { $temperature }, { $volume }. Он сработает при следующем проходе gas-reactions.
message-mixture-released = Смесь { $number } освобождена.
message-mixture-edit-failed = Не удалось изменить смесь { $number }: { $message }

# Gas reactions.

tree-kind-reactions = Реакции
tree-kind-reaction = Реакция
tree-menu-add-reaction = Добавить реакцию...

reactions-none = Реакции не настроены.
reactions-new = Новая реакция
reactions-add = Добавить Реакцию
reactions-add-tooltip = Добавляет реакцию в конфигурацию мира. Таймлайн записывает это как одно изменение конфигурации. Линейные реакции получают меньшие ID, поэтому новая линейная реакция меняет номера стандартных реакций.
reactions-reset-form = Сбросить Форму
reactions-column-id = ID
reactions-column-kind = Тип
reactions-column-equation = Уравнение
reactions-column-energy = Энергия (J/mol)
reactions-column-ignition = Воспламенение

reaction-kind-field = Тип
reaction-kind-standard = Стандартная
reaction-kind-linear = Линейная
reaction-kind-tooltip = Стандартная реакция идёт со скоростью k(T), умноженной на концентрацию каждого указанного газа в степени его показателя, где k(T) = A·exp(-Ea/(R·T)). Линейная реакция идёт со скоростью, которая линейно зависит от температуры и умножается на её множители скорости.
reaction-inputs = Входные газы
reaction-outputs = Продукты
reaction-column-gas = Газ
reaction-column-coefficient = моль на моль
reaction-add-input = Добавить Входной Газ
reaction-add-output = Добавить Продукт
reaction-energy-field = Энергия (J/mol)
reaction-energy-tooltip = Энергия, выделяемая на моль реакции. Положительное значение нагревает газ, отрицательное охлаждает.
reaction-requires-ignition = Нужно воспламенение
reaction-rate-group = Скорость
reaction-arrhenius-field = Множитель Аррениуса
reaction-arrhenius-tooltip = Множитель A в k(T) = A·exp(-Ea/(R·T)). Его единицы зависят от суммы показателей. 0 останавливает реакцию.
reaction-activation-field = Энергия активации (J/mol)
reaction-exponents = Показатели
reaction-column-exponent = Показатель
reaction-add-exponent = Добавить Показатель
reaction-exponents-tooltip = Скорость равна k(T), умноженной на концентрацию каждого указанного газа в mol/m³ в степени его показателя. Газ, которого нет в списке, не влияет на скорость.
reaction-low-temperature = Нижняя температура (K)
reaction-low-speed = Скорость внизу (mol/(m³·s))
reaction-low-strict = Остановить ниже нижней температуры
reaction-high-temperature = Верхняя температура (K)
reaction-high-speed = Скорость вверху (mol/(m³·s))
reaction-high-strict = Остановить выше верхней температуры
reaction-linear-tooltip = Скорость - прямая линия через нижнюю и верхнюю точки. Без опций остановки линия продолжается за каждую точку.
reaction-speed-factors = Множители скорости
reaction-add-speed-factor = Добавить Множитель Скорости
reaction-speed-factors-tooltip = Каждый множитель умножает скорость на прямую линию по концентрации одного газа. «Строго» обнуляет множитель за этой точкой. У одного газа может быть несколько множителей.
reaction-column-concentration = Концентрация (mol/m³)
reaction-column-factor = Множитель
reaction-column-strict = Строго
reaction-row-low = Низ
reaction-row-high = Верх
reaction-apply = Применить
reaction-apply-tooltip = Заменяет реакцию в конфигурации мира. Таймлайн записывает это как одно изменение конфигурации. Линейные реакции идут раньше стандартных, поэтому смена типа даёт реакции новый ID.
reaction-revert = Отменить
reaction-unapplied = Есть неприменённые изменения
reaction-remove = Удалить Реакцию

reaction-inputs-required = Реакции нужен хотя бы один входной газ.
reaction-gas-invalid = Выберите зарегистрированный газ в каждой строке.
reaction-gas-duplicate = Газ может встречаться один раз во входных газах, один раз в продуктах и один раз в показателях.
reaction-amount-invalid = Коэффициенты входных газов и продуктов должны быть конечными числами больше 0.
reaction-value-invalid = Каждое число должно быть конечным.
reaction-temperatures-equal = Нижняя и верхняя температуры должны различаться.
reaction-factor-bounds-equal = Каждому множителю скорости нужны разные нижняя и верхняя концентрации.

message-reaction-added = Добавлена реакция #{ $id }: { $equation }.
message-reaction-add-failed = Не удалось добавить реакцию: { $message }
message-reaction-applied = Изменения применены к реакции #{ $id }.
message-reaction-applied-moved = Изменения применены к реакции #{ $old }. Её новый ID: #{ $id }.
message-reaction-removed = Удалена реакция #{ $id }: { $equation }.
message-reaction-edit-failed = Не удалось изменить реакцию #{ $id }: { $message }
