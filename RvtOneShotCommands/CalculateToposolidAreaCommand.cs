using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitLogger;

namespace RvtOneShotCommands
{
    /// <summary>
    /// Рассчитывает площадь профилей топотел и областей топотел
    /// и записывает результат в экземплярный параметр RUS_Area.
    /// Поддерживаются Revit 2025 и 2026.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class CalculateToposolidAreaCommand : IExternalCommand
    {
        public static string IS_TAB_NAME => "АГР";
        public static string IS_NAME => "Рассчитать площадь топотел";
        public static string IS_IMAGE => "RvtOneShotCommands.Resources.CalculateToposolidArea.png";
        public static string IS_DESCRIPTION =>
            "Рассчитывает площадь профилей топотел и областей топотел и записывает результат в RUS_Area.";

        private const string AreaParameterName = "RUS_Area";
        private const double GeometryTolerance = 1e-7;

        /// <summary>
        /// Точка входа команды Revit.
        /// </summary>
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            Result commandResult = Result.Failed;

            int toposolidCount = 0;
            int subdivisionCount = 0;
            int updatedCount = 0;
            int skippedCount = 0;
            int errorCount = 0;

            string documentTitle = "Неизвестный документ";

            try
            {
                ConfigureLogging(commandData);

                Document document =
                    commandData.Application.ActiveUIDocument?.Document;

                if (document == null)
                {
                    throw new InvalidOperationException(
                        "Нет активного документа Revit.");
                }

                documentTitle = document.Title;

                Logger.Info("[CalculateToposolidArea] Начало команды.");
                Logger.Info($"Активный документ: {documentTitle}");
                Logger.Debug($"Целевая версия Revit: {commandData.Application.Application.VersionNumber}");

                List<Toposolid> toposolids =
                    new FilteredElementCollector(document)
                        .OfCategory(BuiltInCategory.OST_Toposolid)
                        .WhereElementIsNotElementType()
                        .OfType<Toposolid>()
                        .ToList();

                List<Toposolid> subdivisions =
                    new FilteredElementCollector(document)
                        .OfCategory(BuiltInCategory.OST_Subdivision)
                        .WhereElementIsNotElementType()
                        .OfType<Toposolid>()
                        .ToList();

                toposolidCount = toposolids.Count;
                subdivisionCount = subdivisions.Count;

                List<Toposolid> elementsToProcess =
                    new List<Toposolid>();

                elementsToProcess.AddRange(toposolids);
                elementsToProcess.AddRange(subdivisions);

                Logger.Info($"Найдено топотел: {toposolidCount}.");
                Logger.Info($"Найдено областей топотел: {subdivisionCount}.");
                Logger.Info($"Всего элементов для обработки: {elementsToProcess.Count}.");

                DebugWindow.AddRow($"Документ: {documentTitle}");
                DebugWindow.AddRow($"Найдено топотел: {toposolidCount}");
                DebugWindow.AddRow($"Найдено областей топотел: {subdivisionCount}");
                DebugWindow.AddRow($"Всего элементов: {elementsToProcess.Count}");

                if (elementsToProcess.Count == 0)
                {
                    Logger.Warning(
                        "[CalculateToposolidArea] В документе нет элементов для обработки.");

                    commandResult = Result.Cancelled;
                    return commandResult;
                }

                using (Transaction transaction =
                       new Transaction(document, "Расчёт площади топотел"))
                {
                    transaction.Start();

                    Logger.Info("[CalculateToposolidArea] Транзакция начата.");

                    foreach (Toposolid toposolid in elementsToProcess)
                    {
                        string elementId =
                            toposolid.Id.GetIdValue().ToString();

                        string elementTypeName =
                            IsSubdivision(toposolid)
                                ? "Область топотела"
                                : "Топотело";

                        try
                        {
                            Logger.Debug(
                                $"Обработка: {elementTypeName}, ID={elementId}.");

                            Parameter areaParameter =
                                toposolid.LookupParameter(AreaParameterName);

                            if (areaParameter == null)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    $"параметр {AreaParameterName} не найден.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            if (areaParameter.IsReadOnly)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    $"параметр {AreaParameterName} доступен только для чтения.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            if (areaParameter.StorageType != StorageType.Double)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    "параметр должен иметь StorageType.Double.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            ForgeTypeId dataType =
                                areaParameter.Definition.GetDataType();

                            if (!dataType.Equals(SpecTypeId.Number))
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    $"параметр {AreaParameterName} должен иметь тип Number.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            ElementId sketchId = toposolid.SketchId;

                            if (sketchId == ElementId.InvalidElementId)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: эскиз не найден.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            Sketch sketch =
                                document.GetElement(sketchId) as Sketch;

                            if (sketch == null)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    "не удалось получить объект Sketch.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            CurveArrArray profile = sketch.Profile;

                            if (profile == null || profile.Size == 0)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: профиль эскиза пуст.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            double areaInternal =
                                CalculateProfileArea(profile);

                            if (areaInternal <= GeometryTolerance)
                            {
                                skippedCount++;

                                string warning =
                                    $"{elementTypeName} ID={elementId}: " +
                                    "не удалось определить положительную площадь профиля.";

                                Logger.Warning(warning);
                                DebugWindow.AddRow($"ПРОПУСК: {warning}");
                                continue;
                            }

                            // Переводим внутреннюю площадь Revit в м².
                            // RUS_Area имеет тип Number, поэтому записываем
                            // числовое значение м² без дополнительного форматирования.
                            double areaSquareMeters =
                                UnitUtils.ConvertFromInternalUnits(
                                    areaInternal,
                                    UnitTypeId.SquareMeters);

                            bool setResult =
                                areaParameter.Set(areaSquareMeters);

                            if (!setResult)
                            {
                                errorCount++;

                                string error =
                                    $"{elementTypeName} ID={elementId}: " +
                                    $"Revit не подтвердил запись параметра {AreaParameterName}.";

                                Logger.Error(error);
                                DebugWindow.AddRow($"ОШИБКА: {error}");
                                continue;
                            }

                            updatedCount++;

                            string success =
                                $"{elementTypeName} ID={elementId}: " +
                                $"площадь {areaSquareMeters:F3} м².";

                            Logger.Info(success);
                            DebugWindow.AddRow($"ОБНОВЛЕНО: {success}");
                        }
                        catch (Exception ex)
                        {
                            errorCount++;

                            Logger.Exception(
                                ex,
                                $"[CalculateToposolidArea] Ошибка обработки " +
                                $"{elementTypeName} ID={elementId}.");

                            DebugWindow.AddRow(
                                $"ОШИБКА: {elementTypeName} ID={elementId}: {ex.Message}");
                        }
                    }

                    transaction.Commit();

                    Logger.Info("[CalculateToposolidArea] Транзакция завершена.");
                }

                commandResult = Result.Succeeded;

                Logger.Info(
                    $"Обработка завершена. Обновлено: {updatedCount}; " +
                    $"пропущено: {skippedCount}; ошибок: {errorCount}.");
            }
            catch (Exception ex)
            {
                message = ex.Message;
                commandResult = Result.Failed;

                Logger.Exception(
                    ex,
                    "[CalculateToposolidArea] Критическая ошибка команды.");

                DebugWindow.AddRow($"КРИТИЧЕСКАЯ ОШИБКА: {ex.Message}");
            }
            finally
            {
                DebugWindow.AddRow("----------------------------------------");
                DebugWindow.AddRow("ИТОГ РАСЧЁТА ПЛОЩАДЕЙ");
                DebugWindow.AddRow($"Документ: {documentTitle}");
                DebugWindow.AddRow($"Топотел найдено: {toposolidCount}");
                DebugWindow.AddRow($"Областей топотел найдено: {subdivisionCount}");
                DebugWindow.AddRow($"Успешно обновлено: {updatedCount}");
                DebugWindow.AddRow($"Пропущено: {skippedCount}");
                DebugWindow.AddRow($"Ошибок: {errorCount}");

                DebugWindow.AddRow(
                    commandResult == Result.Succeeded
                        ? "ИТОГ: Выполнение завершено"
                        : commandResult == Result.Cancelled
                            ? "ИТОГ: Выполнение отменено"
                            : "ИТОГ: Выполнение завершилось с критической ошибкой");

                DebugWindow.Show("Расчёт площади топотел");
            }

            return commandResult;
        }

        /// <summary>
        /// Настраивает файловое логирование и записывает информацию о Revit.
        /// </summary>
        private void ConfigureLogging(ExternalCommandData commandData)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "RvtOneShotCommands",
                "CalculateToposolidArea.log");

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

            Logger.Info(
                "[CalculateToposolidArea] Конфигурация логирования завершена.");
        }

        /// <summary>
        /// Проверяет, относится ли элемент к категории областей топотел.
        /// </summary>
        private static bool IsSubdivision(Toposolid toposolid)
        {
            return toposolid.Category != null &&
                   toposolid.Category.Id.Equals(
                       new ElementId(BuiltInCategory.OST_Subdivision));
        }

        /// <summary>
        /// Рассчитывает площадь профиля по замкнутым контурам.
        /// Вложенные контуры вычитаются из внешних.
        /// </summary>
        private static double CalculateProfileArea(CurveArrArray profile)
        {
            List<List<XYZ>> polygons = new List<List<XYZ>>();

            foreach (CurveArray curveArray in profile)
            {
                List<XYZ> polygon = CreatePolygon(curveArray);

                if (polygon.Count >= 3)
                {
                    polygons.Add(polygon);
                }
            }

            double totalArea = 0.0;

            for (int i = 0; i < polygons.Count; i++)
            {
                double polygonArea =
                    CalculatePolygonArea(polygons[i]);

                if (polygonArea <= GeometryTolerance)
                {
                    continue;
                }

                XYZ testPoint =
                    GetPolygonTestPoint(polygons[i]);

                int nestingDepth = 0;

                for (int j = 0; j < polygons.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    if (IsPointInsidePolygon(testPoint, polygons[j]))
                    {
                        nestingDepth++;
                    }
                }

                // Чётная глубина вложенности — площадь добавляется.
                // Нечётная глубина — площадь вычитается.
                if (nestingDepth % 2 == 0)
                {
                    totalArea += polygonArea;
                }
                else
                {
                    totalArea -= polygonArea;
                }
            }

            return Math.Max(0.0, totalArea);
        }

        /// <summary>
        /// Строит полигон по кривым контура с помощью Tessellate.
        /// </summary>
        private static List<XYZ> CreatePolygon(CurveArray curveArray)
        {
            List<XYZ> points = new List<XYZ>();

            foreach (Curve curve in curveArray)
            {
                IList<XYZ> tessellatedPoints =
                    curve.Tessellate();

                foreach (XYZ point in tessellatedPoints)
                {
                    if (points.Count == 0 ||
                        points[points.Count - 1].DistanceTo(point) >
                        GeometryTolerance)
                    {
                        points.Add(point);
                    }
                }
            }

            // Удаляем последнюю точку, если она совпадает с первой.
            if (points.Count > 1 &&
                points[0].DistanceTo(points[points.Count - 1]) <=
                GeometryTolerance)
            {
                points.RemoveAt(points.Count - 1);
            }

            return points;
        }

        /// <summary>
        /// Вычисляет площадь полигона в плоскости XY методом Гаусса.
        /// </summary>
        private static double CalculatePolygonArea(IList<XYZ> points)
        {
            if (points == null || points.Count < 3)
            {
                return 0.0;
            }

            double signedArea = 0.0;

            for (int i = 0; i < points.Count; i++)
            {
                XYZ current = points[i];
                XYZ next = points[(i + 1) % points.Count];

                signedArea +=
                    current.X * next.Y -
                    next.X * current.Y;
            }

            return Math.Abs(signedArea) * 0.5;
        }

        /// <summary>
        /// Возвращает тестовую точку для проверки вложенности полигона.
        /// </summary>
        private static XYZ GetPolygonTestPoint(IList<XYZ> polygon)
        {
            if (polygon == null || polygon.Count < 3)
            {
                throw new ArgumentException(
                    "Для определения тестовой точки требуется минимум три вершины.");
            }

            XYZ first = polygon[0];

            // Ищем невырожденный треугольник из последовательных вершин.
            for (int i = 1; i < polygon.Count - 1; i++)
            {
                XYZ second = polygon[i];
                XYZ third = polygon[i + 1];

                double cross =
                    (second.X - first.X) * (third.Y - first.Y) -
                    (third.X - first.X) * (second.Y - first.Y);

                if (Math.Abs(cross) > GeometryTolerance)
                {
                    return new XYZ(
                        (first.X + second.X + third.X) / 3.0,
                        (first.Y + second.Y + third.Y) / 3.0,
                        (first.Z + second.Z + third.Z) / 3.0);
                }
            }

            // Резервный вариант для вырожденного контура.
            return new XYZ(
                polygon.Average(point => point.X),
                polygon.Average(point => point.Y),
                polygon.Average(point => point.Z));
        }

        /// <summary>
        /// Проверяет нахождение точки внутри полигона методом Ray Casting.
        /// </summary>
        private static bool IsPointInsidePolygon(
            XYZ point,
            IList<XYZ> polygon)
        {
            bool inside = false;

            for (int i = 0, j = polygon.Count - 1;
                 i < polygon.Count;
                 j = i++)
            {
                XYZ current = polygon[i];
                XYZ previous = polygon[j];

                bool intersects =
                    ((current.Y > point.Y) !=
                     (previous.Y > point.Y)) &&
                    (point.X <
                     (previous.X - current.X) *
                     (point.Y - current.Y) /
                     (previous.Y - current.Y) +
                     current.X);

                if (intersects)
                {
                    inside = !inside;
                }
            }

            return inside;
        }
    }

    /// <summary>
    /// Совместимый способ получения числового значения ElementId
    /// для разных версий Revit API.
    /// </summary>
    internal static class RevitCompatExtensions
    {
        private static readonly PropertyInfo ValueProperty =
            typeof(ElementId).GetProperty(
                "Value",
                BindingFlags.Public | BindingFlags.Instance);

        private static readonly PropertyInfo IntegerValueProperty =
            typeof(ElementId).GetProperty(
                "IntegerValue",
                BindingFlags.Public | BindingFlags.Instance);

        /// <summary>
        /// Получает числовое значение ElementId через Reflection.
        /// Это позволяет не обращаться напрямую к Value или IntegerValue.
        /// </summary>
        public static long GetIdValue(this ElementId elementId)
        {
            if (elementId == null)
            {
                throw new ArgumentNullException(nameof(elementId));
            }

            if (ValueProperty != null)
            {
                object value =
                    ValueProperty.GetValue(elementId, null);

                if (value != null)
                {
                    return Convert.ToInt64(value);
                }
            }

            if (IntegerValueProperty != null)
            {
                object value =
                    IntegerValueProperty.GetValue(elementId, null);

                if (value != null)
                {
                    return Convert.ToInt64(value);
                }
            }

            throw new InvalidOperationException(
                "Не удалось получить числовое значение ElementId.");
        }
    }
}