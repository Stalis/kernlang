# Kern: план рантайм-основ до compile-time

> Задача: сверить концепцию 0.1 с текущим компилятором и получить порядок реализации runtime-ядра. Проверено по исходникам на `bc2182eb328f1fec0564e99fbf34d853b0776309`; GitNexus не использован: `list_repos` не ответил; граф и PDG не обновлялись.
> Evidence provenance schema 2; global dirty digest `9bd8c26b006a67aa4bc1f1ee89c8cb1302431bb2f9b7eb450db29d13284ac7d3`; sorted cited-path manifest: 10 путей; из digest исключён только путь этого плана.

## Цель (§1)

Получить Kern, на котором можно написать обычную программу и библиотеку для .NET: функции, управление потоком, безопасная работа с основными CLR-типами, двусторонний interop и проверяемый `const`. Не вводить обязательный рантайм Kern. До §5 концепта не доходить.

## Текущая реализация (§2–3)

- [verified] `CLI → KernLexer → KernParser → KernIlEmitter → PE/DLL + runtimeconfig`: `src/Kern.Compiler/Program.cs:15–41`, `src/Kern.Compiler/IlEmitter.cs:134–140`.
- [verified] Есть арифметика, локальные переменные, классы, видимость, конструкторы, наследование и методные цепочки (`README.md:14–43,45–83`; исполняемые случаи — `tests/HelloWorld/HelloWorld.proj:6–39`). Верхнеуровневые функции принимают ноль параметров, тело сейчас прямолинейное (`src/Kern.Compiler/KernParser.cs:21–28,98–128,219–273`).
- [verified] Сейчас связывание имён, доступность методов, типизация и расчёт стека переплетены с эмиссией; CLR-поиск ограничен двумя сборками и точным совпадением поддерживаемых сигнатур (`src/Kern.Compiler/KernIlEmitter.cs:450–474,541–587,592–620,681–689`). Текущий TFM — `net8.0` (`src/Kern.Compiler/Kern.Compiler.csproj:1–8`).

## Выводы (§4–5)

- [inferred, source-derived] Расширение `EmitExpression` одновременно на ветвление, CLR generics и `const` дублировало бы семантические решения. До роста грамматики нужен отдельный binder с типизированным деревом и явными ссылками на символы. Граф достижимости нужен при первых ветвлениях, не раньше; SSA и оптимизатор не требуются. Основание: `src/Kern.Compiler/KernIlEmitter.cs:450–474,592–620`; концепция §9.
- [verified, source-derived] Runtime-const независим от compile-time и проверяет путь доступа, а не чистоту или глобальную неизменяемость объекта (`docs/language-concept-v0.1.md:104–157`). Нативные интерфейсы обязательны; структурные контракты открыты (`docs/language-concept-v0.1.md:23–51`).

## Предлагаемая граница (§6)

`AST → binder / typed bound tree → анализ потока → lowering → существующий CIL/metadata emitter`. Синтаксис не связывает имена; binder владеет типами, местами записи, видимостью и диспатчем; lowering владеет IL-стеком и CLR-представлением. Импорт метаданных кормит binder, а не запускает чужой код. Сохранять текущий путь работоспособным после каждого этапа.

## Порядок реализации (§7)

| Шаг | Реализация | Проверяемый результат |
|---|---|---|
| 1. Runtime-контракт | Зафиксировать поддерживаемые формы объявлений, `self`, видимость, порядок вычисления, числовые имена и правила литералов, overflow и преобразований, минимальную политику `null`. Сохранить существующий постфиксный синтаксис. | Позитивные и негативные примеры различают аннотацию, вывод типа, несовместимые типы и выход за диапазон. |
| 2. Граница семантики | Перенести связывание на небольшом сквозном срезе `локальная → выражение → return/вызов`; затем перевести остальные существующие операции. Типизированные узлы содержат разрешённые символы, категории значений/мест записи и исходные диапазоны. | Текущие программы, выходы и ошибки не меняются; ошибку типов можно проверить без эмиссии DLL. |
| 3. Функции и выражения | Общая сигнатура для модульной функции и метода: параметры, возвращаемый тип, передача и рекурсивное разрешение. `Boolean`, сравнения, `!`, `&&`/`\|\|` с коротким замыканием, оговорённые runtime-преобразования. Сохранить один `main`. | Вызов модульной функции с аргументами возвращает значение; RHS короткого замыкания не выполняется; неверная сигнатура отклоняется. |
| 4. Блоки и контроль потока | Блочные области, `if/else`, `while`, `break/continue`, `return` из ветвей. Добавить базовые блоки и анализ достижимости, возврата всех путей и definite assignment; уточнение nullability подключать к этому же анализу, не к генератору IL. Runtime-исключения — отдельная подзадача этого слоя прежде, чем обещать `try/finally`. | Обычный рекурсивный `factorial`, цикл с выходом, недостижимый код, чтение неинициализированной переменной и отсутствующий возврат. |
| 5. CLR-модель типов и диспатча | `struct` (копирование по значению; не терять исходное место при мутации), `enum`, обычные CLR-массивы, номинальные интерфейсы, `virtual/override` и реализация интерфейсов. Явно различать копии, ссылки и boxing; не вводить собственный GC. | Копия структуры независима; массив сохраняет элементы; через ссылку на базовый тип и интерфейс вызывается ожидаемая реализация. |
| 6. Сборки и модули | Явные входные ссылки на сборки; резолвинг по assembly identity; импорт CLR-метаданных с диагностикой неподдерживаемых сигнатур. Минимальные пространства имён/импорты и библиотечный вывод без `main`. Сначала простые сигнатуры, затем интерфейсы/наследование внешних типов. | Kern использует C#-библиотеку, C# использует Kern DLL; двусмысленность и отсутствующая ссылка диагностируются, компилятор не выполняет код из зависимостей. |
| 7. Абстракции runtime | CLR generics **только с параметрами типов** и базовыми ограничениями; детерминированный overload resolution с явной ошибкой неоднозначности; receiver/extension lowering поверх общих сигнатур; минимальный мост к CLR-делегатам без closures. | `Box<Int32>` / `List<Int32>` проходят границу сборок, extension имеет предсказуемый приоритет, делегат вызывается без специального рантайма. |
| 8. Managed-ссылки | Managed `ref` и byref-like типы после стабилизации мест записи и layout. Ввести правила сроков жизни и запрет escape/boxing запрещённых типов; сырые указатели и `unsafe` не входят в безопасный минимум. | Допустимое изменение через ссылку наблюдаемо; ссылка на локальную переменную не утекает, byref-like значение не попадает в неподходящее хранилище. |
| 9. Runtime `const` | `const fn` и `const T`: транзитивно read-only путь через поля и алиасы; mutable → const допустимо, обратное — нет. Запрет мутации, non-const вызовов и утечки mutable-доступа. Разрешить изменение независимого локального состояния; запретить ослабление контракта при override. Внешние API по умолчанию non-const; описать консервативный импорт/экспорт контракта. | Мутация `self.child.value`, мутация через alias и передача mutable-ссылки отвергаются; чтение и изменение независимого локального значения работают. |

## Проверки (§8)

- Стартовая регрессия: `dotnet run --project tests/Lexer/Lexer.csproj`, `dotnet run --project tests/Parser/Parser.csproj`, `dotnet msbuild tests/HelloWorld/HelloWorld.proj`. Существующие проверки: `tests/Lexer/Program.cs:31–55`, `tests/Parser/Program.cs:101–126`, `tests/HelloWorld/HelloWorld.proj:221–245`.
- Каждый этап — как минимум рабочая программа и негативный пример по новому инварианту. С эмиссии сборок добавить отдельные реальные проекты Kern→C# и C#→Kern, проверять запущенный код, а не только метаданные. На ошибке сохранять текущее поведение — без выходных файлов.

## Implementation Context (§11)

```yaml
{
  "implementation_context": {
    "task_summary": "Реализовать проверяемое ядро runtime-языка Kern по концепции 0.1 без compile-time вычислений.",
    "evidence_provenance": {
      "schema_version": 2,
      "head_commit": "bc2182eb328f1fec0564e99fbf34d853b0776309",
      "generated_plan_path": "docs/plans/2026-12-07-gitnexus-plan-kern-runtime-foundations.md",
      "global_dirty_digest": {
        "algorithm": "sha256",
        "canonicalization": "gitnexus-evidence-provenance-v2 NUL-framed UTF-8 records",
        "value": "9bd8c26b006a67aa4bc1f1ee89c8cb1302431bb2f9b7eb450db29d13284ac7d3"
      },
      "cited_path_manifest": [
        {
          "path": "README.md",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:bff93dde862a7f46446cc6720f13949ac4c5285f87bf901e80bde521551f7a6a",
          "index_digest": "sha256:bff93dde862a7f46446cc6720f13949ac4c5285f87bf901e80bde521551f7a6a",
          "worktree_digest": "sha256:bff93dde862a7f46446cc6720f13949ac4c5285f87bf901e80bde521551f7a6a",
          "untracked_digest": "absent"
        },
        {
          "path": "docs/language-concept-v0.1.md",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:39e3f7d8cbd0e0b8d6cd3b490ea8dc0a63edda7567aa54251ff2efdeb0aac0bd",
          "index_digest": "sha256:39e3f7d8cbd0e0b8d6cd3b490ea8dc0a63edda7567aa54251ff2efdeb0aac0bd",
          "worktree_digest": "sha256:39e3f7d8cbd0e0b8d6cd3b490ea8dc0a63edda7567aa54251ff2efdeb0aac0bd",
          "untracked_digest": "absent"
        },
        {
          "path": "src/Kern.Compiler/IlEmitter.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:5584fa5297ae11b5101fefc02d29321c4a84999e5fe602ad3bac862eebffac3d",
          "index_digest": "sha256:5584fa5297ae11b5101fefc02d29321c4a84999e5fe602ad3bac862eebffac3d",
          "worktree_digest": "sha256:5584fa5297ae11b5101fefc02d29321c4a84999e5fe602ad3bac862eebffac3d",
          "untracked_digest": "absent"
        },
        {
          "path": "src/Kern.Compiler/Kern.Compiler.csproj",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:031da6a6f6d810b9f23ffe7818f3acefb7b0ff54b0eb8c6752735ad58d254904",
          "index_digest": "sha256:031da6a6f6d810b9f23ffe7818f3acefb7b0ff54b0eb8c6752735ad58d254904",
          "worktree_digest": "sha256:031da6a6f6d810b9f23ffe7818f3acefb7b0ff54b0eb8c6752735ad58d254904",
          "untracked_digest": "absent"
        },
        {
          "path": "src/Kern.Compiler/KernIlEmitter.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:a460a12704575857648b865e6b9c28c96ba6ae99c4a1bc793ee187b33ca2975e",
          "index_digest": "sha256:a460a12704575857648b865e6b9c28c96ba6ae99c4a1bc793ee187b33ca2975e",
          "worktree_digest": "sha256:a460a12704575857648b865e6b9c28c96ba6ae99c4a1bc793ee187b33ca2975e",
          "untracked_digest": "absent"
        },
        {
          "path": "src/Kern.Compiler/KernParser.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:de64e0b9994d3646388653054391ad13cdbe453cc3920a0fab6943622afae9d3",
          "index_digest": "sha256:de64e0b9994d3646388653054391ad13cdbe453cc3920a0fab6943622afae9d3",
          "worktree_digest": "sha256:de64e0b9994d3646388653054391ad13cdbe453cc3920a0fab6943622afae9d3",
          "untracked_digest": "absent"
        },
        {
          "path": "src/Kern.Compiler/Program.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:eff942a8f9af97e9a91d9099744132d115a340421db9a4f4b4300037159160a6",
          "index_digest": "sha256:eff942a8f9af97e9a91d9099744132d115a340421db9a4f4b4300037159160a6",
          "worktree_digest": "sha256:eff942a8f9af97e9a91d9099744132d115a340421db9a4f4b4300037159160a6",
          "untracked_digest": "absent"
        },
        {
          "path": "tests/HelloWorld/HelloWorld.proj",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:cc9e979e2c60af830a20846354c4c58281cbcb775f84d5ab9d8710f007de9470",
          "index_digest": "sha256:cc9e979e2c60af830a20846354c4c58281cbcb775f84d5ab9d8710f007de9470",
          "worktree_digest": "sha256:cc9e979e2c60af830a20846354c4c58281cbcb775f84d5ab9d8710f007de9470",
          "untracked_digest": "absent"
        },
        {
          "path": "tests/Lexer/Program.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:e159a4eedb41778746eb896bad5222e754c2b5932c2c7ec6a4d03e6691bd8782",
          "index_digest": "sha256:e159a4eedb41778746eb896bad5222e754c2b5932c2c7ec6a4d03e6691bd8782",
          "worktree_digest": "sha256:e159a4eedb41778746eb896bad5222e754c2b5932c2c7ec6a4d03e6691bd8782",
          "untracked_digest": "absent"
        },
        {
          "path": "tests/Parser/Program.cs",
          "object_kind": {
            "head": "regular",
            "index": "regular",
            "worktree": "regular",
            "untracked": "absent"
          },
          "state": "clean",
          "rename_from": null,
          "rename_to": null,
          "head_digest": "sha256:08c3a95571b6684ddc458896b9fa9ca54801e3d3c6e56a3111a2a3ccc7d41bf3",
          "index_digest": "sha256:08c3a95571b6684ddc458896b9fa9ca54801e3d3c6e56a3111a2a3ccc7d41bf3",
          "worktree_digest": "sha256:08c3a95571b6684ddc458896b9fa9ca54801e3d3c6e56a3111a2a3ccc7d41bf3",
          "untracked_digest": "absent"
        }
      ]
    },
    "files_to_modify": [
      {
        "file": "src/Kern.Compiler/KernParser.cs",
        "symbols": [
          "ParseFunction",
          "ParseBody",
          "ParseExpression"
        ],
        "intended_change": "Добавить runtime-синтаксис по этапам; не выполнять связывание в парсере."
      },
      {
        "file": "src/Kern.Compiler/KernIlEmitter.cs",
        "symbols": [
          "EmitExpression",
          "EmitReceiverCall",
          "BindMethod",
          "FindClrType"
        ],
        "intended_change": "Вынести семантические решения в новый typed bound-слой, затем отделить импорт CLR от lowerer."
      },
      {
        "file": "src/Kern.Compiler/IlEmitter.cs",
        "symbols": [
          "DefineMethod",
          "BuildExecutable"
        ],
        "intended_change": "Расширять низкоуровневую запись тел, сигнатур и метаданных; не дублировать семантику языка."
      },
      {
        "file": "src/Kern.Compiler/Program.cs",
        "symbols": [],
        "intended_change": "Вставить binder между парсером и генерацией; позднее подключить явные ссылки и режим библиотечной сборки."
      }
    ],
    "tests": [
      {
        "file": "tests/Lexer/Program.cs",
        "scenarios": [
          "Новые пары операторов и литералы → корректное разбиение и позиции."
        ]
      },
      {
        "file": "tests/Parser/Program.cs",
        "scenarios": [
          "Параметры, блоки, if/while, приоритеты → правильный AST; ошибочный ввод → позиция."
        ]
      },
      {
        "file": "tests/HelloWorld/HelloWorld.proj",
        "scenarios": [
          "Runtime-факториал, копия struct, виртуальный dispatch и двусторонний обмен с C# → ожидаемые значения.",
          "Ошибки definite assignment, ref escape и вложенной мутации const → диагностика, выходные файлы не созданы."
        ]
      }
    ],
    "verification_commands": [
      "dotnet run --project tests/Lexer/Lexer.csproj",
      "dotnet run --project tests/Parser/Parser.csproj",
      "dotnet msbuild tests/HelloWorld/HelloWorld.proj"
    ],
    "assumptions": [
      "Сохранить net8.0 на первом проходе; проверить TFM в Kern.Compiler.csproj перед реализацией.",
      "Программа без comptime остаётся самостоятельной; сквозными тестами проверять отсутствие обязательного рантайма Kern."
    ],
    "open_questions": [
      "Утвердить nullability по умолчанию, канонические числовые имена и overflow, правила импортированных nullable-аннотаций, синтаксис модулей и receiver extension."
    ],
    "avoid": [
      "Не переписывать весь backend за один шаг; переносить binder с сохранением наблюдаемого поведения.",
      "Не добавлять evaluator, comptime-параметры, специализацию по значениям, fixed-size inline-массивы из §5.3 и метапрограммирование.",
      "Не расширять безопасное runtime-ядро до unsafe, нативных function pointers, async и структурных интерфейсов."
    ]
  }
}
```

## Открытые решения и границы (§12)

- [assumed] Сохранить `net8.0` первым целевым TFM и текущий синтаксис; не менять их без отдельного решения. Утвердить имена `i32`/`Int32`, числовые преобразования, nullability и диагностику внешних аннотаций до реализации анализов. Расширенный синтаксис модулей/расширений пока не фиксировать за рамками нужного среза.
- Не включено: evaluator, `comptime fn`, параметры-значения, специализация по значениям, inline-массивы фиксированной длины из §5.3, compile-time reflection/метапрограммирование. Их нельзя заменять ранним вычислением «специальных» выражений в parser или emitter.
- За пределами безопасного runtime-ядра: указатели и `unsafe`, нативные function pointers, closures, async, pattern matching, структурные интерфейсы, IDE/отладчик, собственный runtime. Полная неизменяемость графа при сторонних мутациях не обещается.

## Критерии готовности (§13)

Runtime-факториал и программа с переменными, блоками и циклом выполняются на CLR; сквозной Kern↔C# пример использует библиотеку, структуры, интерфейсный dispatch и обычный generic-тип. Негативные проверки покрывают видимость, definite assignment, escape ссылок и вложенную мутацию из `const fn`. Семантические ошибки выявляются до IL-эмиссии. Для этих результатов не требуется никакой код compile-time evaluator.
