
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using System.Windows.Forms;

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitLogger;
using static System.Net.Mime.MediaTypeNames;
using Form = System.Windows.Forms.Form;

namespace YourPlugin
{
    [Transaction(TransactionMode.Manual)]
    public class CopyAreaRoomParametersCommand : IExternalCommand
    {
        public static string IS_TAB_NAME => "АГР";
        public static string IS_NAME => "Заполнение RUS-параметров помещений и зон";
        public static string IS_IMAGE => "";
        public static string IS_DESCRIPTION =>
            "Копирование системных параметров зон и помещений в RUS-параметры.";

        private readonly List<string> _report = new List<string>();

        /// <summary>
        /// Точка входа команды Revit.
        /// </summary>
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            Result result = Result.Failed;

            try
            {
                ConfigureLogging(commandData);

                Logger.Info("Старт команды");

                UIDocument uidoc = commandData.Application.ActiveUIDocument;
                Document doc = uidoc?.Document;

                if (doc == null)
                {
                    throw new InvalidOperationException(
                        "Нет активного документа Revit.");
                }

                Logger.Info(
                    $"Документ: {doc.Title}");

                using (var form = new CopyParametersForm())
                {
                    if (form.ShowDialog() != DialogResult.OK)
                    {
                        _report.Add("Операция отменена пользователем.");
                        result = Result.Cancelled;
                        return result;
                    }

                    var options = form.GetOptions();

                    Logger.Info(
                        $"Настройки: " +
                        $"Area={options.CopyArea}, " +
                        $"Number={options.CopyNumber}, " +
                        $"Name={options.CopyName}");

                    if (!options.CopyArea &&
                        !options.CopyNumber &&
                        !options.CopyName)
                    {
                        _report.Add("Не выбрано ни одного параметра.");
                        result = Result.Cancelled;
                        return result;
                    }

                    using (Transaction transaction =
                           new Transaction(doc, "Заполнение RUS-параметров"))
                    {
                        transaction.Start();

                        ProcessCategory(
                            doc,
                            BuiltInCategory.OST_Areas,
                            "Зоны",
                            options);

                        ProcessCategory(
                            doc,
                            BuiltInCategory.OST_Rooms,
                            "Помещения",
                            options);

                        transaction.Commit();
                    }
                }

                Logger.Info(
                    "Команда завершена.");

                result = Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Exception(
                    ex,
                    "Ошибка выполнения");

                message = ex.Message;
                _report.Add("ОШИБКА: " + ex.Message);

                result = Result.Failed;
            }
            finally
            {
                try
                {
                    Logger.Info(
                        $"" +
                        $"Формирование отчёта. Строк: {_report.Count}");

                    foreach (string row in _report)
                    {
                        DebugWindow.AddRow(row);
                    }

                    DebugWindow.Show("Результат заполнения RUS-параметров");
                }
                catch (Exception reportException)
                {
                    Logger.Exception(
                        reportException,
                        "Ошибка формирования отчёта");
                }
            }

            return result;
        }

        /// <summary>
        /// Настраивает файловое логирование.
        /// </summary>
        private void ConfigureLogging(
            ExternalCommandData commandData)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "RUSParameters",
                "plugin.log");

            Directory.CreateDirectory(Path.GetDirectoryName(logPath));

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

        /// <summary>
        /// Обрабатывает элементы указанной категории.
        /// </summary>
        private void ProcessCategory(
            Document doc,
            BuiltInCategory category,
            string categoryName,
            CopyOptions options)
        {
            Logger.Info(
                $"Начало обработки: {categoryName}");

            var foundElements = new FilteredElementCollector(doc)
                .OfCategory(category)
                .WhereElementIsNotElementType()
                .ToElements();

            int successCount = 0;
            int skippedCount = 0;
            int errorCount = 0;

            Logger.Info(
                $"" +
                $"{categoryName}: найдено элементов {foundElements.Count}");

            foreach (Element element in foundElements)
            {
                try
                {
                    bool modified = false;

                    if (options.CopyArea)
                    {
                        modified |= CopyParameter(
                            element, "Площадь", "RUS_Area");
                    }

                    if (options.CopyNumber)
                    {
                        modified |= CopyParameter(
                            element, "Номер", "RUS_Number");
                    }

                    if (options.CopyName)
                    {
                        modified |= CopyParameter(
                            element, "Имя", "RUS_Name");
                    }

                    if (modified)
                    {
                        successCount++;

                        Logger.Debug(
                            $"" +
                            $"{categoryName}: обработан элемент " +
                            $"Id={element.Id.GetIdValue()}, " +
                            $"Name={element.Name}");
                    }
                    else
                    {
                        skippedCount++;
                    }
                }
                catch (Exception ex)
                {
                    errorCount++;

                    Logger.Exception(
                        ex,
                        $"" +
                        $"Ошибка элемента Id={element.Id.GetIdValue()}");
                }
            }

            _report.Add("--------------------------------");
            _report.Add(categoryName.ToUpperInvariant());
            _report.Add($"Найдено: {foundElements.Count}");
            _report.Add($"Обработано: {successCount}");
            _report.Add($"Пропущено: {skippedCount}");
            _report.Add($"Ошибок: {errorCount}");

            Logger.Info(
                $"Завершена обработка " +
                $"{categoryName}. Успешно={successCount}, " +
                $"Пропущено={skippedCount}, Ошибок={errorCount}");
        }

        /// <summary>
        /// Копирует значение одного параметра элемента.
        /// </summary>
        private bool CopyParameter(
            Element element,
            string sourceName,
            string targetName)
        {
            Logger.Debug(
                $"" +
                $"CopyParameter: ElementId={element.Id.GetIdValue()}, " +
                $"Source={sourceName}, Target={targetName}");

            Parameter source = element.LookupParameter(sourceName);
            Parameter target = element.LookupParameter(targetName);

            if (source == null)
            {
                Logger.Warning(
                    $"" +
                    $"Не найден исходный параметр '{sourceName}', " +
                    $"ElementId={element.Id.GetIdValue()}");

                return false;
            }

            if (target == null)
            {
                Logger.Warning(
                    $"" +
                    $"Не найден целевой параметр '{targetName}', " +
                    $"ElementId={element.Id.GetIdValue()}");

                return false;
            }

            if (target.IsReadOnly)
            {
                Logger.Warning(
                    $"" +
                    $"Параметр '{targetName}' доступен только для чтения, " +
                    $"ElementId={element.Id.GetIdValue()}");

                return false;
            }

            if (source.StorageType != target.StorageType)
            {
                Logger.Warning(
                    $"" +
                    $"Несовпадение типов: {sourceName}={source.StorageType}, " +
                    $"{targetName}={target.StorageType}");

                return false;
            }

            switch (source.StorageType)
            {
                case StorageType.Double:
                    if (source.Definition.GetDataType() ==
                        SpecTypeId.Area)
                    {
                        double areaInSquareMeters =
                            UnitUtils.ConvertFromInternalUnits(
                                source.AsDouble(),
                                UnitTypeId.SquareMeters);

                        target.Set(areaInSquareMeters);

                        Logger.Debug(
                            $"Площадь преобразована в м²: " +
                            $"{areaInSquareMeters}");
                    }
                    else
                    {
                        target.Set(source.AsDouble());
                    }
                    break;

                case StorageType.String:
                    target.Set(source.AsString() ?? string.Empty);
                    break;

                case StorageType.Integer:
                    target.Set(source.AsInteger());
                    break;

                default:
                    Logger.Warning(
                        $"" +
                        $"Неподдерживаемый тип параметра: {source.StorageType}");

                    return false;
            }

            Logger.Debug(
                $"" +
                $"Успешное копирование {sourceName} -> {targetName}, " +
                $"ElementId={element.Id.GetIdValue()}");

            return true;
        }
    }

    /// <summary>
    /// Настройки копирования параметров.
    /// </summary>
    public class CopyOptions
    {
        public bool CopyArea { get; set; }
        public bool CopyNumber { get; set; }
        public bool CopyName { get; set; }
    }

    /// <summary>
    /// Форма выбора копируемых параметров.
    /// </summary>
    public class CopyParametersForm : Form
    {
        private CheckBox _areaCheckBox;
        private CheckBox _numberCheckBox;
        private CheckBox _nameCheckBox;

        public CopyParametersForm()
        {
            SetupForm();
            SetupControls();
        }

        /// <summary>
        /// Настраивает окно.
        /// </summary>
        private void SetupForm()
        {
            Text = "Заполнение RUS-параметров";
            Width = 390;
            Height = 245;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
        }

        /// <summary>
        /// Создаёт элементы интерфейса.
        /// </summary>
        private void SetupControls()
        {
            var title = new System.Windows.Forms.Label
            {
                Text = "Выберите параметры для копирования:",
                Left = 15,
                Top = 15,
                Width = 340,
                Height = 25
            };

            _areaCheckBox = new CheckBox
            {
                Text = "Площадь → RUS_Area",
                Left = 25,
                Top = 55,
                Width = 310,
                Checked = true,
                AutoSize = true
            };

            _numberCheckBox = new CheckBox
            {
                Text = "Номер → RUS_Number",
                Left = 25,
                Top = 85,
                Width = 310,
                Checked = false,
                AutoSize = true
            };

            _nameCheckBox = new CheckBox
            {
                Text = "Имя → RUS_Name",
                Left = 25,
                Top = 115,
                Width = 310,
                Checked = false,
                AutoSize = true
            };

            var runButton = new Button
            {
                Text = "Выполнить",
                Left = 190,
                Top = 165,
                Width = 140,
                Height = 30,
                DialogResult = DialogResult.OK
            };

            var cancelButton = new Button
            {
                Text = "Отмена",
                Left = 35,
                Top = 165,
                Width = 120,
                Height = 30,
                DialogResult = DialogResult.Cancel
            };

            Controls.Add(title);
            Controls.Add(_areaCheckBox);
            Controls.Add(_numberCheckBox);
            Controls.Add(_nameCheckBox);
            Controls.Add(runButton);
            Controls.Add(cancelButton);

            AcceptButton = runButton;
            CancelButton = cancelButton;
        }

        /// <summary>
        /// Возвращает выбранные настройки.
        /// </summary>
        public CopyOptions GetOptions()
        {
            return new CopyOptions
            {
                CopyArea = _areaCheckBox.Checked,
                CopyNumber = _numberCheckBox.Checked,
                CopyName = _nameCheckBox.Checked
            };
        }
    }
}

/// <summary>
/// Совместимое получение числового ID Revit для разных версий API.
/// </summary>
public static class RevitCompatExtensions
{
    private static readonly object LockObject = new object();
    private static System.Reflection.PropertyInfo _valueProperty;
    private static System.Reflection.PropertyInfo _integerValueProperty;
    private static bool _initialized;

    private static void Initialize(Type idType)
    {
        if (_initialized)
            return;

        lock (LockObject)
        {
            if (_initialized)
                return;

            _valueProperty = idType.GetProperty("Value");
            _integerValueProperty = idType.GetProperty("IntegerValue");
            _initialized = true;
        }
    }

    /// <summary>
    /// Возвращает числовой ID элемента для разных версий Revit.
    /// </summary>
    public static long GetIdValue(this ElementId id)
    {
        if (id == null)
            return -1;

        Initialize(id.GetType());

        if (_valueProperty != null)
        {
            object value = _valueProperty.GetValue(id);

            if (value is long longValue)
                return longValue;

            if (value is int intValue)
                return intValue;
        }

        if (_integerValueProperty != null)
        {
            object value = _integerValueProperty.GetValue(id);

            if (value is int intValue)
                return intValue;
        }

        return id.GetHashCode();
    }
}
