
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitLogger;

namespace RevitAnalyticalModelOff
{
    /// <summary>
    /// Отключает аналитическую модель у стен,
    /// перекрытий, фундаментов и несущего каркаса.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class DisableAnalyticalModelCommand : IExternalCommand
    {
        public static string IS_TAB_NAME => "ISTools";
        public static string IS_NAME => "Отключить аналитическую модель R22";
        public static string IS_IMAGE =>
            "RevitAnalyticalModelOff.Resources.analytical_off.png";
        public static string IS_DESCRIPTION =>
            "Отключает аналитическую модель у стен, перекрытий, фундаментов и несущего каркаса.";

        private const string LogFolder = "RevitAnalyticalModelOff";
        private const string LogFile = "plugin.log";

        /// <summary>
        /// Точка входа команды Revit.
        /// </summary>
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            var report = new List<string>();
            Result result = Result.Failed;

            try
            {
                ConfigureLogging(commandData);

                Logger.Info(
                    "[DisableAnalyticalModelCommand] Запуск команды.");

                UIDocument uidoc =
                    commandData.Application.ActiveUIDocument;

                Document doc = uidoc?.Document;

                if (doc == null)
                {
                    report.Add("Активный документ Revit отсутствует.");
                    result = Result.Cancelled;
                    return result;
                }

                Logger.Info(
                    $"[DisableAnalyticalModelCommand] Документ: {doc.Title}");

                report.Add("ОТКЛЮЧЕНИЕ АНАЛИТИЧЕСКОЙ МОДЕЛИ");
                report.Add($"Документ: {doc.Title}");

                var stats = new Statistics();

                List<Element> targetElements =
                    (List<Element>)CollectElements(doc);

                stats.Found = targetElements.Count;

                Logger.Info(
                    $"[DisableAnalyticalModelCommand] Найдено элементов: {stats.Found}");

                report.Add($"Найдено элементов: {stats.Found}");

                if (targetElements.Count == 0)
                {
                    report.Add("Целевые элементы не найдены.");
                    result = Result.Succeeded;
                    return result;
                }

                ProcessElements(doc, targetElements, stats);

                report.Add("--------------------------------");
                report.Add($"Параметр найден: {stats.ParameterFound}");
                report.Add($"Отключено: {stats.Disabled}");
                report.Add($"Уже отключено: {stats.AlreadyDisabled}");
                report.Add($"Параметр отсутствует: {stats.Missing}");
                report.Add($"Только для чтения: {stats.ReadOnly}");
                report.Add($"Ошибок: {stats.Errors}");
                report.Add("--------------------------------");

                report.Add(
                    stats.Errors == 0
                        ? "ИТОГ: Выполнение завершено успешно."
                        : "ИТОГ: Выполнение завершено с ошибками.");

                result = Result.Succeeded;

                Logger.Info(
                    $"[DisableAnalyticalModelCommand] Завершено. " +
                    $"Disabled={stats.Disabled}; " +
                    $"AlreadyDisabled={stats.AlreadyDisabled}; " +
                    $"Missing={stats.Missing}; Errors={stats.Errors}");
            }
            catch (Exception ex)
            {
                Logger.Exception(
                    ex,
                    "[DisableAnalyticalModelCommand] Критическая ошибка.");

                message = ex.Message;

                report.Add("КРИТИЧЕСКАЯ ОШИБКА");
                report.Add(ex.Message);

                result = Result.Failed;
            }
            finally
            {
                foreach (string row in report)
                {
                    DebugWindow.AddRow(row);
                }

                DebugWindow.Show(
                    "Результат отключения аналитической модели");
            }

            return result;
        }

        /// <summary>
        /// Настраивает файловый логгер.
        /// </summary>
        private static void ConfigureLogging(
            ExternalCommandData commandData)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                LogFolder,
                LogFile);

            Logger.SetLogPath(logPath);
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

        private static IList<Element> CollectElements(Document doc)
        {
            var elements = new List<Element>();

            CollectByCategory(
                doc,
                BuiltInCategory.OST_Walls,
                elements);

            CollectByCategory(
                doc,
                BuiltInCategory.OST_Floors,
                elements);

            CollectByCategory(
                doc,
                BuiltInCategory.OST_StructuralFoundation,
                elements);

            CollectByCategory(
                doc,
                BuiltInCategory.OST_StructuralFraming,
                elements);
            CollectByCategory(doc, BuiltInCategory.OST_Columns, elements);
            CollectByCategory(doc, BuiltInCategory.OST_StructuralColumns, elements);

            return elements;
        }

        /// <summary>
        /// Собирает экземпляры элементов заданной категории.
        /// </summary>
        private static void CollectByCategory(
            Document doc,
            BuiltInCategory category,
            IList<Element> elements)
        {
            Logger.Info(
                $"Поиск категории: {category}, ID={(int)category}");

            var found = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .OfCategory(category)
                .ToElements();

            Logger.Info(
                $"Категория {category}: найдено {found.Count}");

            foreach (Element element in found)
            {
                if (!elements.Any(x => x.Id == element.Id))
                {
                    elements.Add(element);
                }
            }
        }

        /// <summary>
        /// Выполняет обработку элементов в одной транзакции.
        /// </summary>
        private static void ProcessElements(
            Document doc,
            IList<Element> targetElements,
            Statistics stats)
        {
            using (Transaction transaction =
                new Transaction(doc, "Отключение аналитической модели"))
            {
                TransactionStatus status = transaction.Start();

                if (status != TransactionStatus.Started)
                {
                    throw new InvalidOperationException(
                        $"Не удалось начать транзакцию: {status}");
                }

                Logger.Info(
                    "[ProcessElements] Транзакция начата.");

                try
                {
                    foreach (Element element in targetElements)
                    {
                        ProcessElement(element, stats);
                    }

                    status = transaction.Commit();

                    if (status != TransactionStatus.Committed)
                    {
                        throw new InvalidOperationException(
                            $"Не удалось зафиксировать транзакцию: {status}");
                    }

                    Logger.Info(
                        "[ProcessElements] Транзакция успешно завершена.");
                }
                catch
                {
                    if (transaction.GetStatus() ==
                        TransactionStatus.Started)
                    {
                        transaction.RollBack();

                        Logger.Warning(
                            "[ProcessElements] Выполнен откат транзакции.");
                    }

                    throw;
                }
            }
        }

        /// <summary>
        /// Проверяет параметр и отключает его, если он включён.
        /// </summary>
        private static void ProcessElement(
            Element element,
            Statistics stats)
        {
            string elementInfo =
                $"ElementId={element.Id.GetIdValue()}; " +
                $"Category={element.Category?.Name}";

            try
            {
                Parameter parameter = element.get_Parameter(
                    BuiltInParameter.STRUCTURAL_ANALYTICAL_MODEL);

                if (parameter == null)
                {
                    stats.Missing++;

                    Logger.Debug(
                        $"[ProcessElement] Параметр отсутствует | {elementInfo}");

                    return;
                }

                stats.ParameterFound++;

                if (parameter.StorageType != StorageType.Integer)
                {
                    stats.Errors++;

                    Logger.Warning(
                        $"[ProcessElement] Неверный тип параметра | {elementInfo}");

                    return;
                }

                if (parameter.IsReadOnly)
                {
                    stats.ReadOnly++;

                    Logger.Warning(
                        $"[ProcessElement] Параметр только для чтения | {elementInfo}");

                    return;
                }

                int currentValue = parameter.AsInteger();

                if (currentValue == 0)
                {
                    stats.AlreadyDisabled++;

                    Logger.Debug(
                        $"[ProcessElement] Уже отключено | {elementInfo}");

                    return;
                }

                if (parameter.Set(0))
                {
                    stats.Disabled++;

                    Logger.Info(
                        $"[ProcessElement] Аналитическая модель отключена | {elementInfo}");
                }
                else
                {
                    stats.Errors++;

                    Logger.Error(
                        $"[ProcessElement] Не удалось установить 0 | {elementInfo}");
                }
            }
            catch (Exception ex)
            {
                stats.Errors++;

                Logger.Exception(
                    ex,
                    $"[ProcessElement] Ошибка обработки | {elementInfo}");
            }
        }

        /// <summary>
        /// Статистика обработки элементов.
        /// </summary>
        private sealed class Statistics
        {
            public int Found { get; set; }
            public int ParameterFound { get; set; }
            public int Disabled { get; set; }
            public int AlreadyDisabled { get; set; }
            public int Missing { get; set; }
            public int ReadOnly { get; set; }
            public int Errors { get; set; }
        }
    }

    /// <summary>
    /// Методы совместимости ElementId для разных версий Revit.
    /// </summary>
    public static class RevitCompatExtensions
    {
        private static readonly System.Reflection.PropertyInfo ValueProperty =
            typeof(ElementId).GetProperty("Value");

        private static readonly System.Reflection.PropertyInfo IntegerValueProperty =
            typeof(ElementId).GetProperty("IntegerValue");

        /// <summary>
        /// Возвращает числовое значение ElementId.
        /// </summary>
        public static long GetIdValue(this ElementId id)
        {
            if (id == null)
                return -1;

            if (ValueProperty != null)
            {
                object value = ValueProperty.GetValue(id);

                if (value is long longValue)
                    return longValue;

                if (value is int intValue)
                    return intValue;
            }

            if (IntegerValueProperty != null)
            {
                object value = IntegerValueProperty.GetValue(id);

                if (value is int intValue)
                    return intValue;
            }

            return id.GetHashCode();
        }
    }
}
