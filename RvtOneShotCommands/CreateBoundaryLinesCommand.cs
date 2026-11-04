using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using Autodesk.Revit.DB.Architecture;
using RevitLogger;
using static RevitLogger.Logger;

[Transaction(TransactionMode.Manual)]
public class CreateBoundaryLinesCommand : IExternalCommand
{
    public static string IS_TAB_NAME => "Работа с помещениями";
    public static string IS_NAME => "Создать линии границ";
    public static string IS_IMAGE => "CreateBoundaryLines";
    public static string IS_DESCRIPTION =>
        "Создаёт редактируемые линии границ по выбранному помещению или зоне.";

    // Допуск диагностики: 1 мм в единицах Revit (футы).
    private const double Tolerance = 1.0 / 304.8;

    private Document _doc;

    /// <summary>
    /// Данные о созданной линии и соответствующей исходной кривой.
    /// </summary>
    private class BoundaryLineData
    {
        public ElementId ElementId { get; set; }
        public Curve OriginalCurve { get; set; }
        public int LoopIndex { get; set; }
        public int SegmentIndex { get; set; }
    }

    public Result Execute(
        ExternalCommandData commandData,
        ref string message,
        ElementSet elements)
    {
        string resultMessage = "";

        try
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;

            if (uiDoc == null)
                throw new InvalidOperationException(
                    "Не открыт документ Revit.");

            _doc = uiDoc.Document;

            string logPath = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "CreateBoundaryLines",
                "plugin.log");

            Directory.CreateDirectory(Path.GetDirectoryName(logPath));

            Logger.SetLogPath(logPath);
            Logger.SetLogLevel(LogLevel.Debug);
            Logger.Init("CreateBoundaryLines");

            Logger.Info("Начало выполнения команды.");

            Element selectedElement;

            try
            {
                Reference reference = uiDoc.Selection.PickObject(
                    ObjectType.Element,
                    new RoomAreaSelectionFilter(),
                    "Выберите помещение или зону");

                selectedElement = _doc.GetElement(reference);
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                Logger.Info("Выбор элемента отменён пользователем.");

                resultMessage = "Создание линий границ отменено.";
                ShowResult(resultMessage);

                return Result.Cancelled;
            }

            if (selectedElement == null)
                throw new InvalidOperationException(
                    "Не удалось получить выбранный элемент.");

            Logger.Info(
                "Выбран элемент: " + selectedElement.Name +
                ", категория: " + selectedElement.Category?.Name +
                ", ID: " + selectedElement.Id);

            ViewPlan targetPlan = GetTargetView(
                selectedElement,
                uiDoc.ActiveView);

            Level level = targetPlan.GenLevel;

            if (level == null)
                throw new InvalidOperationException(
                    "Не удалось определить уровень активного плана.");

            IList<IList<BoundarySegment>> loops =
                GetBoundaryLoops(selectedElement);

            // Получение и диагностика исходной геометрии.
            List<List<Curve>> curvesByLoop =
                PrepareAndDiagnoseCurves(loops);

            int createdCount = 0;

            // ID созданных элементов сохраняются отдельно для каждого контура.
            List<List<ElementId>> createdLoopIds =
                new List<List<ElementId>>();

            // Сохранённые исходные кривые и соответствующие им ModelCurve.
            List<BoundaryLineData> createdLineData =
                new List<BoundaryLineData>();

            // ==================================================
            // ПЕРВАЯ ТРАНЗАКЦИЯ — СОЗДАНИЕ ЛИНИЙ
            // ==================================================

            using (Transaction transaction =
                   new Transaction(_doc, "Создание линий границ"))
            {
                transaction.Start();

                try
                {
                    SketchPlane sketchPlane = CreateSketchPlane(level);

                    if (selectedElement is Room)
                    {
                        createdCount = CreateRoomBoundaryLines(
                            curvesByLoop,
                            sketchPlane,
                            targetPlan,
                            createdLoopIds,
                            createdLineData);
                    }
                    else if (selectedElement is Area)
                    {
                        createdCount = CreateAreaBoundaryLines(
                            curvesByLoop,
                            sketchPlane,
                            targetPlan,
                            createdLoopIds,
                            createdLineData);
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            "Неподдерживаемый тип элемента.");
                    }

                    transaction.Commit();
                }
                catch
                {
                    if (transaction.GetStatus() ==
                        TransactionStatus.Started)
                    {
                        transaction.RollBack();
                    }

                    throw;
                }
            }

            Logger.Info("Первая транзакция завершена.");

            Logger.Info(
                "Создано линий: " + createdCount +
                ". Сохранено исходных кривых: " +
                createdLineData.Count);

            // ==================================================
            // ВТОРАЯ ТРАНЗАКЦИЯ — ВОССТАНОВЛЕНИЕ ГЕОМЕТРИИ
            // ==================================================

            RestoreOriginalBoundaryGeometry(createdLineData);

            Logger.Info(
                "Вторая транзакция завершена.");

            // ==================================================
            // ДИАГНОСТИКА ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ
            // ==================================================

            Logger.Info(
                "==================================================");

            Logger.Info(
                "НАЧАЛО ПОВТОРНОЙ ДИАГНОСТИКИ ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ.");

            DiagnoseCreatedContoursAfterCommit(createdLoopIds);

            bool geometryRestored =
                VerifyRestoredGeometry(createdLineData);

            Logger.Info(
                "==================================================");

            Logger.Info(
                "Команда завершена. Создано сегментов: " +
                createdCount);

            if (geometryRestored)
            {
                Logger.Info(
                    "РЕЗУЛЬТАТ: исходная геометрия восстановлена.");

                resultMessage =
                    "Создание завершено успешно.\n" +
                    "Создано линий границ: " + createdCount +
                    "\n\n" +
                    "Выполнено восстановление геометрии второй транзакцией.\n" +
                    "Контрольная проверка пройдена.\n\n" +
                    "Подробный лог:\n" + logPath;
            }
            else
            {
                Logger.Warning(
                    "РЕЗУЛЬТАТ: не все линии удалось восстановить.");

                resultMessage =
                    "Линии границ созданы: " + createdCount +
                    "\n\n" +
                    "Вторая транзакция выполнена, но контрольная " +
                    "проверка обнаружила отклонения геометрии.\n" +
                    "Подробности приведены в логе:\n" + logPath;
            }

            ShowResult(resultMessage);

            return Result.Succeeded;
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            Logger.Info("Операция отменена пользователем.");

            resultMessage = "Создание линий границ отменено.";
            ShowResult(resultMessage);

            return Result.Cancelled;
        }
        catch (Exception ex)
        {
            message = ex.Message;

            Logger.Error("Ошибка создания линий границ: " + ex);

            resultMessage =
                "Не удалось создать линии границ.\n\n" +
                ex.Message;

            ShowResult(resultMessage);

            return Result.Failed;
        }
    }

    /// <summary>
    /// Проверяет соответствие выбранного элемента активному плану.
    /// </summary>
    private ViewPlan GetTargetView(
        Element element,
        View activeView)
    {
        ViewPlan activePlan = activeView as ViewPlan;

        if (activePlan == null || activePlan.GenLevel == null)
            throw new InvalidOperationException(
                "Активный вид должен быть планом этажа или планом зон.");

        if (element is Room)
        {
            Room room = (Room)element;

            if (activePlan.ViewType != ViewType.FloorPlan)
                throw new InvalidOperationException(
                    "Для помещения необходимо открыть план этажа.");

            if (room.LevelId != activePlan.GenLevel.Id)
                throw new InvalidOperationException(
                    "Помещение находится на другом уровне.");

            Logger.Info(
                "Активный план этажа соответствует помещению. " +
                "Уровень: " + activePlan.GenLevel.Name);

            return activePlan;
        }

        if (element is Area)
        {
            Area area = (Area)element;

            if (activePlan.ViewType != ViewType.AreaPlan)
                throw new InvalidOperationException(
                    "Для зоны необходимо открыть план зон.");

            if (area.LevelId != activePlan.GenLevel.Id)
                throw new InvalidOperationException(
                    "Зона находится на другом уровне.");

            if (area.AreaScheme == null ||
                activePlan.AreaScheme == null)
                throw new InvalidOperationException(
                    "Не удалось определить схему зон.");

            if (area.AreaScheme.Id != activePlan.AreaScheme.Id)
                throw new InvalidOperationException(
                    "Зона и активный план принадлежат разным схемам.");

            Logger.Info(
                "Активный план зон соответствует выбранной зоне. " +
                "Уровень: " + activePlan.GenLevel.Name +
                ", схема: " + area.AreaScheme.Name);

            return activePlan;
        }

        throw new InvalidOperationException(
            "Выбранный элемент не является помещением или зоной.");
    }

    /// <summary>
    /// Получает контуры пространственного элемента.
    /// </summary>
    private IList<IList<BoundarySegment>> GetBoundaryLoops(
        Element element)
    {
        SpatialElement spatialElement = element as SpatialElement;

        if (spatialElement == null)
            throw new InvalidOperationException(
                "Не удалось получить пространственный элемент.");

        SpatialElementBoundaryOptions options =
            new SpatialElementBoundaryOptions();

        IList<IList<BoundarySegment>> loops =
            spatialElement.GetBoundarySegments(options);

        if (loops == null || loops.Count == 0)
            throw new InvalidOperationException(
                "У выбранного элемента отсутствуют границы.");

        int totalSegments = 0;

        foreach (IList<BoundarySegment> loop in loops)
        {
            if (loop != null)
                totalSegments += loop.Count;
        }

        Logger.Info(
            "Получено контуров: " + loops.Count +
            ", сегментов: " + totalSegments);

        return loops;
    }

    /// <summary>
    /// Извлекает кривые и записывает диагностику их геометрии.
    /// </summary>
    private List<List<Curve>> PrepareAndDiagnoseCurves(
        IList<IList<BoundarySegment>> loops)
    {
        List<List<Curve>> result = new List<List<Curve>>();

        for (int loopIndex = 0; loopIndex < loops.Count; loopIndex++)
        {
            IList<BoundarySegment> loop = loops[loopIndex];

            List<Curve> curves = new List<Curve>();

            Logger.Info(
                "==================================================");
            Logger.Info(
                "АНАЛИЗ ИСХОДНОГО КОНТУРА №" + (loopIndex + 1));

            for (int i = 0; i < loop.Count; i++)
            {
                BoundarySegment segment = loop[i];
                Curve curve = segment.GetCurve();

                if (curve == null)
                {
                    Logger.Warning(
                        "Контур " + (loopIndex + 1) +
                        ", сегмент " + (i + 1) +
                        ": GetCurve вернул null.");

                    continue;
                }

                curves.Add(curve.Clone());

                XYZ start = curve.GetEndPoint(0);
                XYZ end = curve.GetEndPoint(1);

                Logger.Info(
                    "Сегмент " + (i + 1) +
                    ": тип=" + curve.GetType().Name +
                    ", длина=" + Mm(curve.Length) + " мм" +
                    ", начало=" + Point(start) +
                    ", конец=" + Point(end) +
                    ", исходный элемент ID=" + segment.ElementId);

                Logger.Debug(
                    "Сегмент " + (i + 1) +
                    ": ограниченная кривая=" + curve.IsBound);
            }

            DiagnoseLoopConnections(curves, loopIndex + 1);

            result.Add(curves);
        }

        return result;
    }

    /// <summary>
    /// Проверяет стыки соседних исходных сегментов контура.
    /// </summary>
    private void DiagnoseLoopConnections(
        List<Curve> curves,
        int loopNumber)
    {
        if (curves.Count < 2)
            return;

        Logger.Info(
            "ПРОВЕРКА ИСХОДНЫХ СТЫКОВ КОНТУРА №" + loopNumber);

        for (int i = 0; i < curves.Count; i++)
        {
            int nextIndex = (i + 1) % curves.Count;

            Curve current = curves[i];
            Curve next = curves[nextIndex];

            XYZ currentStart = current.GetEndPoint(0);
            XYZ currentEnd = current.GetEndPoint(1);

            XYZ nextStart = next.GetEndPoint(0);
            XYZ nextEnd = next.GetEndPoint(1);

            double directGap = currentEnd.DistanceTo(nextStart);
            double reverseGap = currentEnd.DistanceTo(nextEnd);

            Logger.Info(
                "Стык сегментов " + (i + 1) +
                " -> " + (nextIndex + 1) +
                ": расстояние конец->начало=" +
                Mm(directGap) + " мм" +
                ", конец->конец=" + Mm(reverseGap) + " мм");

            if (directGap > Tolerance)
            {
                Logger.Warning(
                    "Обнаружен разрыв или несовпадение исходного стыка. " +
                    "Контур " + loopNumber +
                    ", сегменты " + (i + 1) +
                    " и " + (nextIndex + 1) +
                    ", отклонение=" + Mm(directGap) + " мм.");
            }

            Line firstLine = current as Line;
            Line secondLine = next as Line;

            if (firstLine != null && secondLine != null)
            {
                DiagnoseLineIntersection(
                    firstLine,
                    secondLine,
                    i + 1,
                    nextIndex + 1,
                    loopNumber);
            }
        }
    }

    /// <summary>
    /// Вычисляет пересечение продолжений двух прямых в XY.
    /// Результат используется только для диагностики.
    /// </summary>
    private void DiagnoseLineIntersection(
        Line first,
        Line second,
        int firstIndex,
        int secondIndex,
        int loopNumber)
    {
        XYZ p = first.GetEndPoint(0);
        XYZ p2 = first.GetEndPoint(1);

        XYZ q = second.GetEndPoint(0);
        XYZ q2 = second.GetEndPoint(1);

        double rx = p2.X - p.X;
        double ry = p2.Y - p.Y;

        double sx = q2.X - q.X;
        double sy = q2.Y - q.Y;

        double denominator = Cross2D(rx, ry, sx, sy);

        if (Math.Abs(denominator) < 1e-12)
        {
            Logger.Debug(
                "Сегменты " + firstIndex + " и " + secondIndex +
                ": прямые параллельны или почти параллельны.");

            return;
        }

        double qpx = q.X - p.X;
        double qpy = q.Y - p.Y;

        double t = Cross2D(qpx, qpy, sx, sy) / denominator;

        XYZ intersection = new XYZ(
            p.X + t * rx,
            p.Y + t * ry,
            (p.Z + q.Z) / 2.0);

        double distanceToFirstEnd =
            intersection.DistanceTo(p2);

        double distanceToSecondStart =
            intersection.DistanceTo(q);

        Logger.Info(
            "ПЕРЕСЕЧЕНИЕ ПРОДОЛЖЕНИЙ: контур " + loopNumber +
            ", сегменты " + firstIndex + " и " + secondIndex +
            ". Точка пересечения=" + Point(intersection) +
            ". До конца первого сегмента=" +
            Mm(distanceToFirstEnd) + " мм" +
            ". До начала второго сегмента=" +
            Mm(distanceToSecondStart) + " мм");

        if (distanceToFirstEnd > Tolerance ||
            distanceToSecondStart > Tolerance)
        {
            Logger.Warning(
                "Пересечение продолжений не совпадает с концами " +
                "исходных сегментов. Возможно, угол стен требует " +
                "геометрической обработки.");
        }
    }

    /// <summary>
    /// Создаёт рабочую плоскость на высоте уровня.
    /// </summary>
    private SketchPlane CreateSketchPlane(Level level)
    {
        Plane plane = Plane.CreateByNormalAndOrigin(
            XYZ.BasisZ,
            new XYZ(0, 0, level.Elevation));

        SketchPlane sketchPlane =
            SketchPlane.Create(_doc, plane);

        Logger.Info(
            "Создан SketchPlane. Уровень: " + level.Name +
            ", отметка: " + Mm(level.Elevation) + " мм");

        return sketchPlane;
    }

    /// <summary>
    /// Создаёт линии границ помещения.
    /// Сохраняет исходные кривые для последующего восстановления.
    /// </summary>
    private int CreateRoomBoundaryLines(
        List<List<Curve>> loops,
        SketchPlane sketchPlane,
        ViewPlan targetPlan,
        List<List<ElementId>> createdLoopIds,
        List<BoundaryLineData> createdLineData)
    {
        int createdCount = 0;

        for (int loopIndex = 0; loopIndex < loops.Count; loopIndex++)
        {
            List<Curve> curves = loops[loopIndex];

            CurveArray curveArray = new CurveArray();

            foreach (Curve curve in curves)
                curveArray.Append(curve);

            if (curveArray.Size == 0)
                continue;

            Logger.Info(
                "Создание линий помещения. Контур " +
                (loopIndex + 1) +
                ", исходных кривых: " + curveArray.Size);

            ModelCurveArray created =
                _doc.Create.NewRoomBoundaryLines(
                    sketchPlane,
                    curveArray,
                    targetPlan);

            int actualCount = created == null ? 0 : created.Size;

            Logger.Info(
                "Revit создал ModelCurve: " + actualCount);

            if (actualCount != curves.Count)
            {
                throw new InvalidOperationException(
                    "Количество созданных линий помещения (" +
                    actualCount +
                    ") не совпадает с количеством исходных кривых (" +
                    curves.Count + ").");
            }

            List<ElementId> ids = new List<ElementId>();

            List<ModelCurve> createdCurves =
                new List<ModelCurve>();

            if (created != null)
            {
                for (int i = 0; i < created.Size; i++)
                {
                    ModelCurve modelCurve = created.get_Item(i);

                    if (modelCurve == null)
                        throw new InvalidOperationException(
                            "Revit вернул пустую созданную линию.");

                    ids.Add(modelCurve.Id);
                    createdCurves.Add(modelCurve);

                    createdLineData.Add(new BoundaryLineData
                    {
                        ElementId = modelCurve.Id,
                        OriginalCurve = curves[i].Clone(),
                        LoopIndex = loopIndex,
                        SegmentIndex = i
                    });

                    Logger.Debug(
                        "Сохранено соответствие: контур " +
                        (loopIndex + 1) +
                        ", сегмент " + (i + 1) +
                        ", ID=" + modelCurve.Id);
                }

                DiagnoseCreatedRoomCurves(
                    curves,
                    created,
                    loopIndex + 1);

                DiagnoseCreatedLoopConnections(
                    createdCurves,
                    loopIndex + 1,
                    "ВО ВРЕМЯ СОЗДАНИЯ");
            }

            createdLoopIds.Add(ids);
            createdCount += actualCount;
        }

        return createdCount;
    }

    /// <summary>
    /// Сравнивает исходные кривые помещения с созданными ModelCurve.
    /// </summary>
    private void DiagnoseCreatedRoomCurves(
        List<Curve> sourceCurves,
        ModelCurveArray created,
        int loopNumber)
    {
        if (created == null)
        {
            Logger.Warning(
                "Revit вернул null вместо ModelCurveArray.");

            return;
        }

        for (int i = 0; i < created.Size; i++)
        {
            ModelCurve modelCurve = created.get_Item(i);
            Curve createdCurve = modelCurve.GeometryCurve;

            XYZ createdStart = createdCurve.GetEndPoint(0);
            XYZ createdEnd = createdCurve.GetEndPoint(1);

            Logger.Info(
                "СОЗДАННАЯ ЛИНИЯ: контур " + loopNumber +
                ", индекс " + (i + 1) +
                ", ID=" + modelCurve.Id +
                ", тип=" + createdCurve.GetType().Name +
                ", начало=" + Point(createdStart) +
                ", конец=" + Point(createdEnd));

            int bestSourceIndex = -1;
            double bestDistance = double.MaxValue;

            for (int j = 0; j < sourceCurves.Count; j++)
            {
                Curve source = sourceCurves[j];

                double direct =
                    source.GetEndPoint(0).DistanceTo(createdStart) +
                    source.GetEndPoint(1).DistanceTo(createdEnd);

                double reverse =
                    source.GetEndPoint(0).DistanceTo(createdEnd) +
                    source.GetEndPoint(1).DistanceTo(createdStart);

                double distance = Math.Min(direct, reverse);

                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestSourceIndex = j;
                }
            }

            if (bestSourceIndex >= 0)
            {
                Logger.Info(
                    "Сравнение с исходным сегментом " +
                    (bestSourceIndex + 1) +
                    ": суммарное отклонение концов=" +
                    Mm(bestDistance) + " мм");

                if (bestDistance > Tolerance * 2)
                {
                    Logger.Warning(
                        "Геометрия созданной линии отличается " +
                        "от исходного сегмента. Контур " + loopNumber +
                        ", ModelCurve ID=" + modelCurve.Id);
                }
            }
        }
    }

    /// <summary>
    /// Создаёт линии границ зоны и сохраняет исходные кривые.
    /// </summary>
    private int CreateAreaBoundaryLines(
        List<List<Curve>> loops,
        SketchPlane sketchPlane,
        ViewPlan targetPlan,
        List<List<ElementId>> createdLoopIds,
        List<BoundaryLineData> createdLineData)
    {
        int createdCount = 0;

        for (int loopIndex = 0; loopIndex < loops.Count; loopIndex++)
        {
            List<ModelCurve> createdCurves =
                new List<ModelCurve>();

            List<ElementId> ids =
                new List<ElementId>();

            for (int segmentIndex = 0;
                 segmentIndex < loops[loopIndex].Count;
                 segmentIndex++)
            {
                Curve curve = loops[loopIndex][segmentIndex];

                ModelCurve modelCurve =
                    _doc.Create.NewAreaBoundaryLine(
                        sketchPlane,
                        curve,
                        targetPlan);

                if (modelCurve == null)
                    throw new InvalidOperationException(
                        "Не удалось создать линию границы зоны.");

                createdCurves.Add(modelCurve);
                ids.Add(modelCurve.Id);

                createdLineData.Add(new BoundaryLineData
                {
                    ElementId = modelCurve.Id,
                    OriginalCurve = curve.Clone(),
                    LoopIndex = loopIndex,
                    SegmentIndex = segmentIndex
                });

                createdCount++;

                Curve createdCurve = modelCurve.GeometryCurve;

                Logger.Info(
                    "Создана линия зоны. ID=" + modelCurve.Id +
                    ", начало=" + Point(createdCurve.GetEndPoint(0)) +
                    ", конец=" + Point(createdCurve.GetEndPoint(1)));
            }

            DiagnoseCreatedLoopConnections(
                createdCurves,
                loopIndex + 1,
                "ВО ВРЕМЯ СОЗДАНИЯ");

            createdLoopIds.Add(ids);
        }

        return createdCount;
    }

    /// <summary>
    /// Восстанавливает исходную геометрию созданных линий
    /// во второй транзакции.
    /// </summary>
    /// <summary>
    /// Восстанавливает исходную геометрию созданных линий
    /// во второй транзакции.
    /// Сначала выполняет Regenerate, затем восстанавливает
    /// исходные координаты вершин.
    /// </summary>
    private void RestoreOriginalBoundaryGeometry(
        List<BoundaryLineData> lineData)
    {
        if (lineData == null || lineData.Count == 0)
            throw new InvalidOperationException(
                "Нет данных для восстановления геометрии.");

        Logger.Info("==================================================");
        Logger.Info("НАЧАЛО ВОССТАНОВЛЕНИЯ ГЕОМЕТРИИ.");
        Logger.Info("Количество линий: " + lineData.Count);

        using (Transaction transaction =
            new Transaction(_doc, "Восстановление геометрии линий границ"))
        {
            transaction.Start();

            try
            {
                // ==================================================
                // ЭТАП 1. REGENERATE ДО ВОССТАНОВЛЕНИЯ ВЕРШИН
                // ==================================================

                Logger.Info(
                    "Выполняется Regenerate перед восстановлением геометрии.");

                _doc.Regenerate();

                Logger.Info(
                    "Regenerate завершён. Начинается восстановление вершин.");

                // ==================================================
                // ЭТАП 2. ВОССТАНОВЛЕНИЕ ИСХОДНЫХ КООРДИНАТ
                // ==================================================

                int restoredCount = 0;

                foreach (BoundaryLineData data in lineData)
                {
                    Element element = _doc.GetElement(data.ElementId);

                    ModelCurve modelCurve = element as ModelCurve;

                    if (modelCurve == null)
                    {
                        throw new InvalidOperationException(
                            "Не удалось получить созданную линию. ID=" +
                            data.ElementId);
                    }

                    LocationCurve location =
                        modelCurve.Location as LocationCurve;

                    if (location == null)
                    {
                        throw new InvalidOperationException(
                            "У созданной линии отсутствует LocationCurve. ID=" +
                            data.ElementId);
                    }

                    if (data.OriginalCurve == null)
                    {
                        throw new InvalidOperationException(
                            "Не сохранена исходная кривая. ID=" +
                            data.ElementId);
                    }

                    Curve currentCurve = location.Curve;

                    Logger.Info(
                        "ВОССТАНОВЛЕНИЕ: контур " +
                        (data.LoopIndex + 1) +
                        ", сегмент " + (data.SegmentIndex + 1) +
                        ", ID=" + data.ElementId);

                    Logger.Info(
                        "Текущая геометрия после Regenerate: " +
                        "начало=" +
                        Point(currentCurve.GetEndPoint(0)) +
                        ", конец=" +
                        Point(currentCurve.GetEndPoint(1)));

                    Logger.Info(
                        "Исходная геометрия: " +
                        "начало=" +
                        Point(data.OriginalCurve.GetEndPoint(0)) +
                        ", конец=" +
                        Point(data.OriginalCurve.GetEndPoint(1)));

                    // Восстанавливаем исходную геометрию.
                    // Дополнительный Regenerate после этого
                    // намеренно не вызываем.
                    location.Curve = data.OriginalCurve.Clone();

                    restoredCount++;

                    Logger.Info(
                        "Исходная геометрия назначена. ID=" +
                        data.ElementId);
                }

                Logger.Info(
                    "Восстановление завершено. Обработано линий: " +
                    restoredCount);

                // ==================================================
                // ЭТАП 3. ПРОВЕРКА ДО COMMIT
                // ==================================================

                Logger.Info(
                    "Проверка геометрии непосредственно перед Commit.");

                foreach (BoundaryLineData data in lineData)
                {
                    Element element = _doc.GetElement(data.ElementId);

                    ModelCurve modelCurve = element as ModelCurve;

                    if (modelCurve == null)
                    {
                        Logger.Warning(
                            "Не удалось получить линию перед Commit. ID=" +
                            data.ElementId);

                        continue;
                    }

                    LocationCurve location =
                        modelCurve.Location as LocationCurve;

                    if (location == null)
                        continue;

                    Curve actualCurve = location.Curve;

                    double deviation = GetCurveDeviation(
                        data.OriginalCurve,
                        actualCurve);

                    Logger.Info(
                        "Проверка перед Commit: " +
                        "контур " + (data.LoopIndex + 1) +
                        ", сегмент " + (data.SegmentIndex + 1) +
                        ", ID=" + data.ElementId +
                        ", отклонение концов=" +
                        Mm(deviation) + " мм");

                    if (deviation > Tolerance)
                    {
                        Logger.Warning(
                            "Отклонение обнаружено до Commit. ID=" +
                            data.ElementId +
                            ", отклонение=" + Mm(deviation) + " мм.");
                    }
                }

                // ВАЖНО:
                // После назначения исходных кривых Regenerate
                // не вызывается. Проверяем, сохранит ли Revit
                // исходные координаты при фиксации транзакции.

                Logger.Info(
                    "Дополнительный Regenerate после восстановления " +
                    "не выполняется.");

                transaction.Commit();
            }
            catch
            {
                if (transaction.GetStatus() ==
                    TransactionStatus.Started)
                {
                    transaction.RollBack();
                }

                Logger.Error(
                    "Ошибка восстановления геометрии. " +
                    "Вторая транзакция отменена.");

                throw;
            }
        }

        Logger.Info(
            "Вторая транзакция зафиксирована.");

        Logger.Info(
            "КОНЕЦ ВОССТАНОВЛЕНИЯ ГЕОМЕТРИИ.");

        Logger.Info("==================================================");
    }

    /// <summary>
    /// Вычисляет суммарное отклонение концов двух кривых.
    /// Учитывает возможное обратное направление кривой.
    /// </summary>
    private double GetCurveDeviation(
        Curve originalCurve,
        Curve actualCurve)
    {
        XYZ originalStart = originalCurve.GetEndPoint(0);
        XYZ originalEnd = originalCurve.GetEndPoint(1);

        XYZ actualStart = actualCurve.GetEndPoint(0);
        XYZ actualEnd = actualCurve.GetEndPoint(1);

        double directDeviation =
            originalStart.DistanceTo(actualStart) +
            originalEnd.DistanceTo(actualEnd);

        double reverseDeviation =
            originalStart.DistanceTo(actualEnd) +
            originalEnd.DistanceTo(actualStart);

        return Math.Min(
            directDeviation,
            reverseDeviation);
    }

    /// <summary>
    /// Проверяет восстановление геометрии после второй транзакции.
    /// </summary>
    private bool VerifyRestoredGeometry(
        List<BoundaryLineData> lineData)
    {
        Logger.Info("==================================================");
        Logger.Info("КОНТРОЛЬ ВОССТАНОВЛЕННОЙ ГЕОМЕТРИИ.");

        bool allRestored = true;

        int checkedCount = 0;
        int errorCount = 0;

        foreach (BoundaryLineData data in lineData)
        {
            Element element = _doc.GetElement(data.ElementId);

            ModelCurve modelCurve = element as ModelCurve;

            if (modelCurve == null)
            {
                Logger.Error(
                    "Не удалось получить линию после второй транзакции. ID=" +
                    data.ElementId);

                allRestored = false;
                errorCount++;

                continue;
            }

            LocationCurve location =
                modelCurve.Location as LocationCurve;

            if (location == null)
            {
                Logger.Error(
                    "Не удалось получить LocationCurve. ID=" +
                    data.ElementId);

                allRestored = false;
                errorCount++;

                continue;
            }

            Curve actualCurve = location.Curve;

            double deviation = GetCurveDeviation(
                data.OriginalCurve,
                actualCurve);

            checkedCount++;

            Logger.Info(
                "КОНТРОЛЬ: контур " + (data.LoopIndex + 1) +
                ", сегмент " + (data.SegmentIndex + 1) +
                ", ID=" + data.ElementId);

            Logger.Info(
                "Исходное начало=" +
                Point(data.OriginalCurve.GetEndPoint(0)) +
                ", исходный конец=" +
                Point(data.OriginalCurve.GetEndPoint(1)));

            Logger.Info(
                "Фактическое начало=" +
                Point(actualCurve.GetEndPoint(0)) +
                ", фактический конец=" +
                Point(actualCurve.GetEndPoint(1)));

            Logger.Info(
                "Суммарное отклонение концов=" +
                Mm(deviation) + " мм");

            if (deviation > Tolerance)
            {
                allRestored = false;
                errorCount++;

                Logger.Warning(
                    "ГЕОМЕТРИЯ НЕ ВОССТАНОВЛЕНА. " +
                    "Контур " + (data.LoopIndex + 1) +
                    ", сегмент " + (data.SegmentIndex + 1) +
                    ", отклонение=" + Mm(deviation) + " мм.");
            }
            else
            {
                Logger.Info(
                    "Геометрия совпадает с исходной.");
            }
        }

        Logger.Info("------------------------------------------");

        Logger.Info(
            "ИТОГ КОНТРОЛЯ: проверено линий=" + checkedCount +
            ", ошибок=" + errorCount +
            ", результат=" +
            (allRestored ? "УСПЕШНО" : "ЕСТЬ ОТКЛОНЕНИЯ"));

        Logger.Info("==================================================");

        return allRestored;
    }

    /// <summary>
    /// Проверяет стыки созданных линий.
    /// Может вызываться во время создания и после Commit.
    /// </summary>
    private void DiagnoseCreatedLoopConnections(
        IList<ModelCurve> curves,
        int loopNumber,
        string stage)
    {
        Logger.Info("==================================================");

        Logger.Info(
            "ПРОВЕРКА СТЫКОВ СОЗДАННЫХ ЛИНИЙ. " +
            "Этап: " + stage +
            ". Контур №" + loopNumber);

        if (curves == null || curves.Count < 2)
        {
            Logger.Warning(
                "Недостаточно созданных линий для проверки.");

            return;
        }

        double maxDirectGap = 0;
        double maxMinimumGap = 0;
        int directGapCount = 0;

        for (int i = 0; i < curves.Count; i++)
        {
            int nextIndex = (i + 1) % curves.Count;

            ModelCurve first = curves[i];
            ModelCurve second = curves[nextIndex];

            Curve firstCurve = first.GeometryCurve;
            Curve secondCurve = second.GeometryCurve;

            XYZ firstStart = firstCurve.GetEndPoint(0);
            XYZ firstEnd = firstCurve.GetEndPoint(1);

            XYZ secondStart = secondCurve.GetEndPoint(0);
            XYZ secondEnd = secondCurve.GetEndPoint(1);

            double endStart =
                firstEnd.DistanceTo(secondStart);

            double endEnd =
                firstEnd.DistanceTo(secondEnd);

            double startStart =
                firstStart.DistanceTo(secondStart);

            double startEnd =
                firstStart.DistanceTo(secondEnd);

            double minGap = Math.Min(
                Math.Min(endStart, endEnd),
                Math.Min(startStart, startEnd));

            maxDirectGap = Math.Max(maxDirectGap, endStart);
            maxMinimumGap = Math.Max(maxMinimumGap, minGap);

            Logger.Info("------------------------------------------");

            Logger.Info(
                "СТЫК " + (i + 1) +
                " -> " + (nextIndex + 1));

            Logger.Info(
                "Первая линия ID=" + first.Id +
                ", начало=" + Point(firstStart) +
                ", конец=" + Point(firstEnd));

            Logger.Info(
                "Вторая линия ID=" + second.Id +
                ", начало=" + Point(secondStart) +
                ", конец=" + Point(secondEnd));

            Logger.Info(
                "Расстояния между концами:" +
                " конец-начало=" + Mm(endStart) + " мм;" +
                " конец-конец=" + Mm(endEnd) + " мм;" +
                " начало-начало=" + Mm(startStart) + " мм;" +
                " начало-конец=" + Mm(startEnd) + " мм.");

            Logger.Info(
                "Минимальное расстояние между любыми концами: " +
                Mm(minGap) + " мм.");

            if (endStart > Tolerance)
            {
                directGapCount++;

                Logger.Warning(
                    "НЕ СОВПАДАЮТ НАПРАВЛЕННЫЕ КОНЦЫ! " +
                    "Контур " + loopNumber +
                    ", стык " + (i + 1) +
                    " -> " + (nextIndex + 1) +
                    ", конец первой -> начало второй: " +
                    Mm(endStart) + " мм.");
            }
            else
            {
                Logger.Info(
                    "Направленный стык конец->начало совпадает.");
            }

            if (minGap > Tolerance)
            {
                Logger.Warning(
                    "МЕЖДУ ЛИНИЯМИ НЕТ СОВПАДАЮЩИХ ВЕРШИН! " +
                    "Контур " + loopNumber +
                    ", стык " + (i + 1) +
                    " -> " + (nextIndex + 1) +
                    ", минимальное расстояние=" +
                    Mm(minGap) + " мм.");
            }
        }

        Logger.Info(
            "ИТОГ ПРОВЕРКИ КОНТУРА №" + loopNumber +
            ". Этап: " + stage +
            ". Количество направленных разрывов=" +
            directGapCount +
            ", максимальный зазор конец->начало=" +
            Mm(maxDirectGap) + " мм" +
            ", максимальный минимальный зазор=" +
            Mm(maxMinimumGap) + " мм.");

        Logger.Info("==================================================");
    }

    /// <summary>
    /// После Commit повторно получает все линии из документа
    /// и проверяет геометрию сохранённых элементов.
    /// </summary>
    private void DiagnoseCreatedContoursAfterCommit(
        List<List<ElementId>> createdLoopIds)
    {
        Logger.Info("==================================================");
        Logger.Info("ДИАГНОСТИКА ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ.");
        Logger.Info("Повторное получение элементов из документа.");

        int totalLines = 0;
        int totalGaps = 0;

        for (int loopIndex = 0;
             loopIndex < createdLoopIds.Count;
             loopIndex++)
        {
            List<ModelCurve> modelCurves =
                new List<ModelCurve>();

            Logger.Info("------------------------------------------");
            Logger.Info(
                "ПОВТОРНАЯ ПРОВЕРКА КОНТУРА №" +
                (loopIndex + 1));

            List<ElementId> ids = createdLoopIds[loopIndex];

            for (int i = 0; i < ids.Count; i++)
            {
                ElementId id = ids[i];

                Element element = _doc.GetElement(id);
                ModelCurve modelCurve = element as ModelCurve;

                if (modelCurve == null)
                {
                    Logger.Warning(
                        "Не удалось повторно получить ModelCurve. ID=" +
                        id);

                    continue;
                }

                Curve curve = modelCurve.GeometryCurve;

                XYZ start = curve.GetEndPoint(0);
                XYZ end = curve.GetEndPoint(1);

                Logger.Info(
                    "ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ: линия №" + (i + 1) +
                    ", ID=" + modelCurve.Id +
                    ", тип=" + curve.GetType().Name +
                    ", начало=" + Point(start) +
                    ", конец=" + Point(end) +
                    ", длина=" + Mm(curve.Length) + " мм");

                modelCurves.Add(modelCurve);
                totalLines++;
            }

            if (modelCurves.Count < 2)
            {
                Logger.Warning(
                    "В контуре недостаточно повторно полученных " +
                    "линий для проверки.");

                continue;
            }

            DiagnoseCreatedLoopConnections(
                modelCurves,
                loopIndex + 1,
                "ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ");

            for (int i = 0; i < modelCurves.Count; i++)
            {
                int nextIndex = (i + 1) % modelCurves.Count;

                Curve first = modelCurves[i].GeometryCurve;
                Curve second = modelCurves[nextIndex].GeometryCurve;

                double gap = first.GetEndPoint(1).DistanceTo(
                    second.GetEndPoint(0));

                if (gap > Tolerance)
                    totalGaps++;
            }
        }

        Logger.Info("------------------------------------------");

        Logger.Info(
            "ОБЩИЙ ИТОГ ПОСЛЕ ВТОРОЙ ТРАНЗАКЦИИ: " +
            "контуров=" + createdLoopIds.Count +
            ", повторно получено линий=" + totalLines +
            ", направленных разрывов=" + totalGaps);

        Logger.Info("КОНЕЦ ДИАГНОСТИКИ.");
        Logger.Info("==================================================");
    }

    /// <summary>
    /// Векторное произведение двух векторов в XY.
    /// </summary>
    private double Cross2D(
        double ax,
        double ay,
        double bx,
        double by)
    {
        return ax * by - ay * bx;
    }

    /// <summary>
    /// Форматирует точку в миллиметрах.
    /// </summary>
    private string Point(XYZ point)
    {
        return "(" +
            Mm(point.X) + "; " +
            Mm(point.Y) + "; " +
            Mm(point.Z) + ") мм";
    }

    /// <summary>
    /// Переводит внутренние единицы Revit (футы) в миллиметры.
    /// </summary>
    private string Mm(double internalValue)
    {
        double value = internalValue * 304.8;

        return value.ToString(
            "F3",
            CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Выводит итог выполнения команды в DebugWindow.
    /// </summary>
    private void ShowResult(string text)
    {
        try
        {
            DebugWindow.AddRow(text);
            DebugWindow.Show();
        }
        catch (Exception ex)
        {
            try
            {
                Logger.Error(
                    "Ошибка отображения DebugWindow: " + ex);
            }
            catch
            {
                // Не заменяем исходную ошибку ошибкой окна.
            }
        }
    }

    /// <summary>
    /// Фильтр выбора помещений и зон.
    /// </summary>
    private class RoomAreaSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element element)
        {
            return element is Room || element is Area;
        }

        public bool AllowReference(
            Reference reference,
            XYZ position)
        {
            return false;
        }
    }
}