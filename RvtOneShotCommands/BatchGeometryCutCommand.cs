
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using RevitLogger;

namespace BatchGeometryCut
{
    /// <summary>
    /// Пакетно вырезает геометрию элементов незакреплёнными пустотами семейств.
    /// Первый набор — целевые элементы, второй — режущие семейства.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class BatchGeometryCutCommand : IExternalCommand
    {
        public static string IS_TAB_NAME => "Commands";
        public static string IS_NAME => "Пакетное вырезание";
        public static string IS_IMAGE => "BatchGeometryCut.Resources.cut.png";
        public static string IS_DESCRIPTION =>
            "Пакетное вырезание элементов пустотами семейств.";

        private const double BOUNDING_BOX_TOLERANCE = 0.000001;

        /// <summary>
        /// Выполняет пакетное вырезание выбранных элементов пустотами семейств.
        /// </summary>
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            bool loggerInitialized = false;
            bool cancelled = false;
            bool failed = false;

            int targetCount = 0;
            int cutterCount = 0;
            int attemptedCount = 0;
            int successCount = 0;
            int skippedCount = 0;
            int boundingBoxSkippedCount = 0;
            int errorCount = 0;

            string documentTitle = "<не определён>";
            string finalMessage = "Команда не завершена.";

            Stopwatch totalTimer = Stopwatch.StartNew();

            try
            {
                ConfigureLogging(commandData);
                loggerInitialized = true;

                Logger.Info(
                    "[BatchGeometryCutCommand] Запуск оптимизированного пакетного вырезания.");

                UIDocument uidoc =
                    commandData.Application.ActiveUIDocument;

                if (uidoc == null || uidoc.Document == null)
                {
                    throw new InvalidOperationException(
                        "Нет активного документа Revit.");
                }

                Document doc = uidoc.Document;
                documentTitle = doc.Title;

                if (doc.IsFamilyDocument)
                {
                    throw new InvalidOperationException(
                        "Команда предназначена для проектного документа Revit.");
                }

                // Первый набор — элементы, которые нужно вырезать.
                Logger.Info(
                    "[BatchGeometryCutCommand] Выбор целевых элементов.");

                IList<Reference> targetReferences =
                    uidoc.Selection.PickObjects(
                        ObjectType.Element,
                        "Выберите элементы, ИЗ КОТОРЫХ нужно вырезать геометрию.");

                List<Element> targets =
                    ResolveElements(doc, targetReferences);

                targetCount = targets.Count;

                if (targets.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Не выбраны целевые элементы.");
                }

                // Второй набор — семейства с пустотами.
                Logger.Info(
                    "[BatchGeometryCutCommand] Выбор режущих семейств.");

                IList<Reference> cutterReferences =
                    uidoc.Selection.PickObjects(
                        ObjectType.Element,
                        "Выберите семейства с пустотами.");

                List<Element> selectedCutters =
                    ResolveElements(doc, cutterReferences);

                cutterCount = selectedCutters.Count;

                if (selectedCutters.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Не выбраны режущие элементы.");
                }

                // Однократная проверка режущих семейств.
                List<Element> cutters =
                    FilterVoidCutters(selectedCutters, ref skippedCount);

                if (cutters.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Не найдено семейств, поддерживающих вырезание пустотами. " +
                        "Проверьте наличие незакреплённых пустот и параметр " +
                        "«Вырезать пустотами при загрузке».");
                }

                Logger.Info(
                    $"[BatchGeometryCutCommand] Наборы готовы | " +
                    $"Targets={targets.Count} | Cutters={cutters.Count}");

                // Один раз рассчитываем габариты каждого элемента.
                Stopwatch boundsTimer = Stopwatch.StartNew();

                Dictionary<long, WorldBounds?> targetBounds =
                    BuildBoundsCache(targets);

                Dictionary<long, WorldBounds?> cutterBounds =
                    BuildBoundsCache(cutters);

                boundsTimer.Stop();

                Logger.Info(
                    $"[BatchGeometryCutCommand] Кэш габаритов построен | " +
                    $"Time={boundsTimer.Elapsed.TotalSeconds:F2}s");

                int totalPairs = targets.Count * cutters.Count;

                Logger.Info(
                    $"[BatchGeometryCutCommand] Начало обработки | " +
                    $"Pairs={totalPairs}");

                Stopwatch processingTimer = Stopwatch.StartNew();

                using (Transaction transaction =
                       new Transaction(doc, "Пакетное вырезание пустотами"))
                {
                    TransactionStatus startStatus = transaction.Start();

                    if (startStatus != TransactionStatus.Started)
                    {
                        throw new InvalidOperationException(
                            $"Не удалось начать транзакцию: {startStatus}.");
                    }

                    try
                    {
                        foreach (Element target in targets)
                        {
                            long targetId = target.Id.GetIdValue();

                            bool canBeCut;

                            try
                            {
                                // Проверяем один раз для целевого элемента.
                                canBeCut =
                                    InstanceVoidCutUtils.CanBeCutWithVoid(target);
                            }
                            catch (Exception ex)
                            {
                                errorCount++;

                                Logger.Exception(
                                    ex,
                                    $"[BatchGeometryCutCommand] Ошибка проверки " +
                                    $"целевого элемента | TargetId={targetId}");

                                continue;
                            }

                            if (!canBeCut)
                            {
                                skippedCount += cutters.Count;

                                Logger.Warning(
                                    $"[BatchGeometryCutCommand] Элемент не поддерживает " +
                                    $"вырезание пустотами | TargetId={targetId}");

                                continue;
                            }

                            foreach (Element cutter in cutters)
                            {
                                long cutterId = cutter.Id.GetIdValue();

                                if (targetId == cutterId)
                                {
                                    skippedCount++;
                                    continue;
                                }

                                // Предварительная фильтрация по габаритам.
                                WorldBounds? targetBox =
                                    targetBounds[targetId];

                                WorldBounds? cutterBox =
                                    cutterBounds[cutterId];

                                // Если габариты известны и не пересекаются,
                                // пару можно безопасно пропустить.
                                // Если габариты неизвестны — проверяем через API.
                                if (targetBox.HasValue &&
                                    cutterBox.HasValue &&
                                    !targetBox.Value.Intersects(
                                        cutterBox.Value,
                                        BOUNDING_BOX_TOLERANCE))
                                {
                                    boundingBoxSkippedCount++;
                                    skippedCount++;
                                    continue;
                                }

                                attemptedCount++;

                                string pairContext =
                                    $"TargetId={targetId} | " +
                                    $"CutterId={cutterId}";

                                try
                                {
                                    // Не создаём повторное вырезание.
                                    if (InstanceVoidCutUtils.InstanceVoidCutExists(
                                            target,
                                            cutter))
                                    {
                                        skippedCount++;
                                        continue;
                                    }

                                    using (SubTransaction subTransaction =
                                           new SubTransaction(doc))
                                    {
                                        TransactionStatus subStatus =
                                            subTransaction.Start();

                                        if (subStatus != TransactionStatus.Started)
                                        {
                                            throw new InvalidOperationException(
                                                $"Не удалось начать SubTransaction: {subStatus}.");
                                        }

                                        try
                                        {
                                            InstanceVoidCutUtils.AddInstanceVoidCut(
                                                doc,
                                                target,
                                                cutter);

                                            TransactionStatus commitStatus =
                                                subTransaction.Commit();

                                            if (commitStatus !=
                                                TransactionStatus.Committed)
                                            {
                                                throw new InvalidOperationException(
                                                    $"SubTransaction не зафиксирована: {commitStatus}.");
                                            }

                                            successCount++;
                                        }
                                        catch
                                        {
                                            if (subTransaction.GetStatus() ==
                                                TransactionStatus.Started)
                                            {
                                                subTransaction.RollBack();
                                            }

                                            throw;
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    errorCount++;

                                    Logger.Exception(
                                        ex,
                                        $"[BatchGeometryCutCommand] Ошибка пары | " +
                                        pairContext);
                                }
                            }
                        }

                        // Одна регенерация вместо регенерации после каждой пары.
                        if (successCount > 0)
                        {
                            Stopwatch regenerateTimer = Stopwatch.StartNew();

                            doc.Regenerate();

                            regenerateTimer.Stop();

                            Logger.Info(
                                $"[BatchGeometryCutCommand] Регенерация завершена | " +
                                $"Time={regenerateTimer.Elapsed.TotalSeconds:F2}s");

                            TransactionStatus commitStatus =
                                transaction.Commit();

                            if (commitStatus != TransactionStatus.Committed)
                            {
                                successCount = 0;

                                throw new InvalidOperationException(
                                    $"Основная транзакция не зафиксирована: {commitStatus}.");
                            }
                        }
                        else
                        {
                            transaction.RollBack();
                        }
                    }
                    catch
                    {
                        if (transaction.GetStatus() ==
                            TransactionStatus.Started)
                        {
                            transaction.RollBack();
                        }

                        successCount = 0;
                        throw;
                    }
                }

                processingTimer.Stop();

                finalMessage = successCount > 0
                    ? "Пакетное вырезание завершено."
                    : "Ни одного вырезания не создано.";

                Logger.Info(
                    $"[BatchGeometryCutCommand] Обработка завершена | " +
                    $"Time={processingTimer.Elapsed.TotalSeconds:F2}s | " +
                    $"Success={successCount} | " +
                    $"Skipped={skippedCount} | " +
                    $"Errors={errorCount}");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                cancelled = true;
                finalMessage = "Выбор отменён пользователем.";

                if (loggerInitialized)
                {
                    Logger.Warning(
                        "[BatchGeometryCutCommand] Пользователь отменил выбор.");
                }
            }
            catch (Exception ex)
            {
                failed = true;
                finalMessage = $"Ошибка выполнения: {ex.Message}";
                message = ex.Message;

                if (loggerInitialized)
                {
                    Logger.Exception(
                        ex,
                        "[BatchGeometryCutCommand] Критическая ошибка.");
                }
            }
            finally
            {
                totalTimer.Stop();

                try
                {
                    DebugWindow.AddRow("ПАКЕТНОЕ ВЫРЕЗАНИЕ");
                    DebugWindow.AddRow("--------------------------------");
                    DebugWindow.AddRow($"Документ: {documentTitle}");
                    DebugWindow.AddRow($"Целевых элементов: {targetCount}");
                    DebugWindow.AddRow($"Режущих элементов: {cutterCount}");
                    DebugWindow.AddRow($"Проверено пар через API: {attemptedCount}");
                    DebugWindow.AddRow(
                        $"Отсеяно по BoundingBox: {boundingBoxSkippedCount}");
                    DebugWindow.AddRow($"Успешно создано вырезаний: {successCount}");
                    DebugWindow.AddRow($"Пропущено: {skippedCount}");
                    DebugWindow.AddRow($"Ошибок: {errorCount}");
                    DebugWindow.AddRow(
                        $"Общее время: {totalTimer.Elapsed.TotalSeconds:F2} сек.");
                    DebugWindow.AddRow("--------------------------------");
                    DebugWindow.AddRow(finalMessage);

                    if (cancelled)
                    {
                        DebugWindow.AddRow("РЕЗУЛЬТАТ: отменено.");
                    }
                    else if (failed)
                    {
                        DebugWindow.AddRow("РЕЗУЛЬТАТ: ошибка.");
                    }
                    else if (errorCount > 0 || skippedCount > 0)
                    {
                        DebugWindow.AddRow("РЕЗУЛЬТАТ: завершено с пропусками.");
                    }
                    else
                    {
                        DebugWindow.AddRow("РЕЗУЛЬТАТ: успешно.");
                    }

                    DebugWindow.Show("Отчёт пакетного вырезания");
                }
                catch (Exception ex)
                {
                    if (loggerInitialized)
                    {
                        Logger.Exception(
                            ex,
                            "[BatchGeometryCutCommand] Ошибка отчёта.");
                    }
                }
            }

            if (cancelled)
                return Result.Cancelled;

            return failed ? Result.Failed : Result.Succeeded;
        }

        /// <summary>
        /// Проверяет выбранные элементы на возможность вырезания пустотами.
        /// </summary>
        private List<Element> FilterVoidCutters(
            List<Element> elements,
            ref int skippedCount)
        {
            List<Element> result = new List<Element>();

            foreach (Element element in elements)
            {
                try
                {
                    if (InstanceVoidCutUtils.IsVoidInstanceCuttingElement(element))
                    {
                        result.Add(element);
                    }
                    else
                    {
                        skippedCount++;

                        Logger.Warning(
                            $"[BatchGeometryCutCommand] Элемент не является " +
                            $"режущим пустотным семейством | Id={element.Id.GetIdValue()}");
                    }
                }
                catch (Exception ex)
                {
                    skippedCount++;

                    Logger.Exception(
                        ex,
                        $"[BatchGeometryCutCommand] Ошибка проверки режущего " +
                        $"элемента | Id={element.Id.GetIdValue()}");
                }
            }

            return result;
        }

        /// <summary>
        /// Строит кэш габаритов элементов в координатах модели.
        /// </summary>
        private Dictionary<long, WorldBounds?> BuildBoundsCache(
            List<Element> elements)
        {
            Dictionary<long, WorldBounds?> result =
                new Dictionary<long, WorldBounds?>();

            foreach (Element element in elements)
            {
                long id = element.Id.GetIdValue();

                try
                {
                    result[id] = GetWorldBounds(element);
                }
                catch (Exception ex)
                {
                    // При неизвестных габаритах пару не отбрасываем.
                    result[id] = null;

                    Logger.Debug(
                        $"[BatchGeometryCutCommand] Не удалось получить " +
                        $"BoundingBox | Id={id} | {ex.Message}");
                }
            }

            return result;
        }

        /// <summary>
        /// Получает мировой BoundingBox с учётом Transform.
        /// </summary>
        private WorldBounds? GetWorldBounds(Element element)
        {
            BoundingBoxXYZ box = element.get_BoundingBox(null);

            if (box == null)
                return null;

            XYZ min = box.Min;
            XYZ max = box.Max;

            XYZ[] corners =
            {
                new XYZ(min.X, min.Y, min.Z),
                new XYZ(min.X, min.Y, max.Z),
                new XYZ(min.X, max.Y, min.Z),
                new XYZ(min.X, max.Y, max.Z),
                new XYZ(max.X, min.Y, min.Z),
                new XYZ(max.X, min.Y, max.Z),
                new XYZ(max.X, max.Y, min.Z),
                new XYZ(max.X, max.Y, max.Z)
            };

            Transform transform = box.Transform;

            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double minZ = double.MaxValue;

            double maxX = double.MinValue;
            double maxY = double.MinValue;
            double maxZ = double.MinValue;

            foreach (XYZ corner in corners)
            {
                XYZ point = transform.OfPoint(corner);

                minX = Math.Min(minX, point.X);
                minY = Math.Min(minY, point.Y);
                minZ = Math.Min(minZ, point.Z);

                maxX = Math.Max(maxX, point.X);
                maxY = Math.Max(maxY, point.Y);
                maxZ = Math.Max(maxZ, point.Z);
            }

            return new WorldBounds(
                minX, minY, minZ,
                maxX, maxY, maxZ);
        }

        /// <summary>
        /// Преобразует ссылки выбора в список уникальных элементов.
        /// </summary>
        private List<Element> ResolveElements(
            Document document,
            IList<Reference> references)
        {
            List<Element> result = new List<Element>();
            HashSet<long> uniqueIds = new HashSet<long>();

            foreach (Reference reference in references)
            {
                Element element = document.GetElement(reference);

                if (element == null)
                    continue;

                long id = element.Id.GetIdValue();

                if (uniqueIds.Add(id))
                {
                    result.Add(element);

                    Logger.Debug(
                        $"[BatchGeometryCutCommand] Выбран элемент | " +
                        $"Id={id} | Name={GetElementName(element)}");
                }
            }

            return result;
        }

        /// <summary>
        /// Возвращает имя элемента.
        /// </summary>
        private string GetElementName(Element element)
        {
            if (element == null)
                return "<null>";

            try
            {
                return element.Name ?? "<без имени>";
            }
            catch
            {
                return "<имя недоступно>";
            }
        }

        /// <summary>
        /// Инициализирует логирование команды.
        /// </summary>
        private void ConfigureLogging(ExternalCommandData commandData)
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "BatchGeometryCut");

            Directory.CreateDirectory(logDirectory);

            Logger.SetLogPath(
                Path.Combine(logDirectory, "plugin.log"));

            Logger.SetLogLevel(Logger.LogLevel.Debug);

            Logger.Init(
                hostName: "Autodesk Revit",
                hostVersionNumber:
                    commandData.Application.Application.VersionNumber,
                hostBuild:
                    commandData.Application.Application.VersionBuild,
                hasActiveDocument:
                    commandData.Application.ActiveUIDocument != null);
        }
    }

    /// <summary>
    /// Габариты элемента в координатах модели.
    /// </summary>
    internal struct WorldBounds
    {
        public readonly double MinX;
        public readonly double MinY;
        public readonly double MinZ;
        public readonly double MaxX;
        public readonly double MaxY;
        public readonly double MaxZ;

        public WorldBounds(
            double minX, double minY, double minZ,
            double maxX, double maxY, double maxZ)
        {
            MinX = minX;
            MinY = minY;
            MinZ = minZ;

            MaxX = maxX;
            MaxY = maxY;
            MaxZ = maxZ;
        }

        /// <summary>
        /// Проверяет пересечение двух габаритных параллелепипедов.
        /// </summary>
        public bool Intersects(WorldBounds other, double tolerance)
        {
            return
                MinX <= other.MaxX + tolerance &&
                MaxX + tolerance >= other.MinX &&
                MinY <= other.MaxY + tolerance &&
                MaxY + tolerance >= other.MinY &&
                MinZ <= other.MaxZ + tolerance &&
                MaxZ + tolerance >= other.MinZ;
        }
    }

    /// <summary>
    /// Совместимое получение числового значения ElementId для Revit 2022–2026.
    /// </summary>
    public static class RevitCompatExtensions
    {
        private static readonly object SyncRoot = new object();

        private static PropertyInfo _valueProperty;
        private static PropertyInfo _integerValueProperty;
        private static bool _initialized;

        /// <summary>
        /// Получает числовое значение ElementId через кэшированное Reflection.
        /// </summary>
        public static long GetIdValue(this ElementId elementId)
        {
            if (elementId == null)
                return -1;

            InitializeProperties();

            if (_valueProperty != null)
            {
                object value = _valueProperty.GetValue(elementId, null);

                if (value != null)
                    return Convert.ToInt64(value);
            }

            if (_integerValueProperty != null)
            {
                object value =
                    _integerValueProperty.GetValue(elementId, null);

                if (value != null)
                    return Convert.ToInt64(value);
            }

            throw new NotSupportedException(
                "Не найдено свойство ElementId Value или IntegerValue.");
        }

        /// <summary>
        /// Один раз находит и кэширует свойства ElementId.
        /// </summary>
        private static void InitializeProperties()
        {
            if (_initialized)
                return;

            lock (SyncRoot)
            {
                if (_initialized)
                    return;

                Type type = typeof(ElementId);

                _valueProperty = type.GetProperty(
                    "Value",
                    BindingFlags.Instance | BindingFlags.Public);

                _integerValueProperty = type.GetProperty(
                    "IntegerValue",
                    BindingFlags.Instance | BindingFlags.Public);

                _initialized = true;
            }
        }
    }
}
