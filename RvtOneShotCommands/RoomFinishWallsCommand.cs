using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using RevitLogger;
using static System.Net.Mime.MediaTypeNames;
using RevitOperationCanceled = Autodesk.Revit.Exceptions.OperationCanceledException;
using System;
using System.Reflection;
using Autodesk.Revit.DB;
using RevitLogger;
using ComboBox = System.Windows.Forms.ComboBox;
using Form = System.Windows.Forms.Form;
using System.Drawing;
using Color = System.Drawing.Color;

namespace RoomFinishWalls
{
    /// <summary>
    /// Создаёт стены отделки по внешнему контуру помещения и соединяет их
    /// с базовыми стенами, чтобы проёмы дверей/окон вырезались и в отделке.
    /// Высота отделки берётся из параметра помещения «Полная высота».
    /// </summary>
    [Autodesk.Revit.Attributes.Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
    public class RoomFinishWallsCommand : IExternalCommand
    {
        public static string IS_TAB_NAME => "ISTools";
        public static string IS_NAME => "Отделка стен";
        public static string IS_IMAGE => "RoomFinishWalls.Resources.icon.png";
        public static string IS_DESCRIPTION => "Создаёт стены отделки по границам помещения и соединяет их с основой для вырезания проёмов. Высота — из параметра «Полная высота».";

        private const string HeightParameterName = "Полная высота";
        private const double MinSegmentLength = 1.0 / 304.8; // 1 мм во внутренних единицах

        // Статистика выполнения; сбрасывается при каждом запуске.
        private int _segmentsFound, _created, _joined, _joinFailed, _skipped, _errors;
        private readonly List<string> _problemRows = new List<string>();
        private string _logPath = "";
        private int _cornerJoined, _cornerFailed;
        /// <summary>Точка входа команды Revit.</summary>
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            ConfigureLogging(commandData);
            ResetState();
            try
            {
                Logger.Info($"[RoomFinishWalls] Старт команды | Revit={commandData.Application.Application.VersionNumber}");
                return Run(commandData, ref message);
            }
            catch (RevitOperationCanceled)
            {
                Logger.Info("[RoomFinishWalls] Выбор помещения отменён пользователем (Esc)");
                DebugWindow.AddRow("Отменено пользователем: помещение не выбрано");
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "[RoomFinishWalls] Ошибка выполнения команды");
                DebugWindow.AddRow($"ОШИБКА: {ex.Message}");
                message = ex.Message;
                return Result.Failed;
            }
            finally
            {
                ShowReportSafely();
            }
        }

        /// <summary>Настраивает файловый лог и снимок окружения.</summary>
        private void ConfigureLogging(ExternalCommandData commandData)
        {
            _logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Temp", "RoomFinishWalls", "plugin.log");
            Logger.SetLogPath(_logPath);
            Logger.SetLogLevel(Logger.LogLevel.Debug);
            Logger.Init(
                hostName: "Autodesk Revit",
                hostVersionNumber: commandData.Application.Application.VersionNumber,
                hostBuild: commandData.Application.Application.VersionBuild,
                hasActiveDocument: commandData.Application.ActiveUIDocument != null);
        }

        private void ResetState()
        {
            _segmentsFound = _created = _joined = _joinFailed = _skipped = _errors = 0;
            _problemRows.Clear();
            _cornerJoined = _cornerFailed = 0;
        }

        /// <summary>Основной сценарий: входные данные → границы → транзакция.</summary>
        private Result Run(ExternalCommandData commandData, ref string message)
        {
            var uidoc = commandData.Application.ActiveUIDocument;
            var doc = uidoc?.Document;
            Logger.Debug($"[RoomFinishWalls] ActiveDocument={doc?.Title ?? "null"} | Path={doc?.PathName ?? "null"}");
            if (doc == null)
                return Fail(ref message, "Нет активного документа. Откройте модель с помещениями.");

            var inputResult = GatherInputs(uidoc, out CommandInputs inputs, ref message);
            if (inputResult != Result.Succeeded) return inputResult;

            var segments = GetOuterBoundarySegments(inputs.Room);
            _segmentsFound = segments.Count;
            DebugWindow.AddRow($"Сегментов внешнего контура: {_segmentsFound}");
            if (_segmentsFound == 0)
                return Fail(ref message, "Помещение не имеет границ. Проверьте, что оно окружено стенами.");

            using (var tr = new Transaction(doc, "Отделка стен по границам помещения"))
            {
                tr.Start();
                CreateAndJoinFinishes(doc, inputs, segments);
                tr.Commit();
            }
            Logger.Info($"[RoomFinishWalls] Транзакция завершена | Создано={_created} | Соединено={_joined} | НеСоединено={_joinFailed} | Пропущено={_skipped} | Ошибок={_errors}");

            if (_created == 0)
                return Fail(ref message, "Не создана ни одна стена отделки. Подробности в отчёте и логе.");
            return Result.Succeeded;
        }

        /// <summary>Собирает входные данные: тип стены (форма), помещение, высота.</summary>
        private Result GatherInputs(UIDocument uidoc, out CommandInputs inputs, ref string message)
        {
            inputs = null;
            var items = CollectBasicWallTypeItems(uidoc.Document);
            if (items.Count == 0)
                return Fail(ref message, "В документе нет базовых стен (Basic Wall) для отделки.");

            WallTypeListItem typeItem;
            bool numberIsMm;
            using (var form = new WallTypeSelectionForm(items))
            {
                Logger.Debug($"[RoomFinishWalls] Открыта форма выбора типа | Типов={items.Count}");
                if (form.ShowDialog() != DialogResult.OK)
                {
                    Logger.Info("[RoomFinishWalls] Выбор типа стены отменён пользователем");
                    DebugWindow.AddRow("Отменено пользователем: тип стены не выбран");
                    return Result.Cancelled;
                }
                typeItem = (WallTypeListItem)form.LstWallTypes.SelectedItem;
                numberIsMm = form.NumberParameterIsMillimeters;
            }

            var room = PickRoom(uidoc); // Esc → RevitOperationCanceled, обрабатывается в Execute
            DebugWindow.AddRow($"Тип отделки: {typeItem.Display}");
            DebugWindow.AddRow($"Помещение: №{room.Number} «{room.Name}»");
            Logger.Info($"[RoomFinishWalls] Входные данные | RoomId={room.Id.GetIdValue()} | Number={room.Number} | Name={room.Name} | Level={room.Level.Name} | WallTypeId={typeItem.Id.GetIdValue()} | Type={typeItem.Display} | ЧисловыеЕдиницы={(numberIsMm ? "мм" : "м")}");

            if (!TryReadFinishHeight(room, numberIsMm, out double heightFeet, out string heightError))
                return Fail(ref message, heightError);
            DebugWindow.AddRow($"Высота отделки: {RevitCompatExtensions.InternalToMillimeters(heightFeet):F0} мм (параметр «{HeightParameterName}»)");

            inputs = new CommandInputs { Room = room, WallTypeId = typeItem.Id, HeightFeet = heightFeet };
            return Result.Succeeded;
        }

        /// <summary>Собирает типы базовых стен с толщиной в мм для списка формы.</summary>
        private List<WallTypeListItem> CollectBasicWallTypeItems(Document doc)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
            var basic = all.Where(t => t.Kind == WallKind.Basic)
                           .OrderBy(t => t.FamilyName).ThenBy(t => t.Name).ToList();
            Logger.Debug($"[RoomFinishWalls] Типы стен | Всего={all.Count} | Basic={basic.Count} | Пропущено не-Basic={all.Count - basic.Count}");

            var items = new List<WallTypeListItem>();
            foreach (var t in basic)
            {
                double mm = RevitCompatExtensions.InternalToMillimeters(t.Width);
                items.Add(new WallTypeListItem(t.Id, $"{t.FamilyName} : {t.Name} ({mm:F0} мм)"));
            }
            return items;
        }

        /// <summary>Просит пользователя выбрать помещение в модели.</summary>
        private Room PickRoom(UIDocument uidoc)
        {
            Logger.Debug("[RoomFinishWalls] Ожидание выбора помещения");
            var reference = uidoc.Selection.PickObject(
                ObjectType.Element, new RoomSelectionFilter(), "Выберите помещение для отделки");
            var room = uidoc.Document.GetElement(reference) as Room;
            if (room == null)
                throw new InvalidOperationException("Выбранный элемент не является помещением.");
            if (room.Level == null)
                throw new InvalidOperationException($"Помещение №{room.Number} не привязано к уровню.");
            return room;
        }

        /// <summary>
        /// Читает «Полная высота»: тип «Длина» → значение уже во внутренних футах;
        /// тип «Число» → трактуется в единицах, выбранных в форме (м/мм).
        /// </summary>
        private bool TryReadFinishHeight(Room room, bool numberIsMm, out double heightFeet, out string error)
        {
            heightFeet = 0;
            error = null;
            var p = room.LookupParameter(HeightParameterName);
            if (p == null)
            {
                error = $"У помещения №{room.Number} нет параметра «{HeightParameterName}». Добавьте его и заполните значение.";
                return false;
            }

            double raw;
            if (p.StorageType == StorageType.Double) raw = p.AsDouble();
            else if (p.StorageType == StorageType.Integer) raw = p.AsInteger();
            else
            {
                error = $"Параметр «{HeightParameterName}» имеет тип {p.StorageType}, ожидается число.";
                return false;
            }
            if (raw <= 0)
            {
                error = $"Параметр «{HeightParameterName}» = {raw}: высота должна быть больше нуля.";
                return false;
            }

            bool isLength = RevitCompatExtensions.IsLengthParameter(p.Definition);
            if (isLength)
                heightFeet = raw; // «Длина»: AsDouble уже во внутренних единицах
            else
                heightFeet = RevitCompatExtensions.MillimetersToInternal(numberIsMm ? raw : raw * 1000.0);

            Logger.Info($"[RoomFinishWalls] Высота | Raw={raw} | Storage={p.StorageType} | IsLength={isLength} | Трактовка={(isLength ? "внутренние футы" : numberIsMm ? "мм" : "м")} | Feet={heightFeet:F4}");
            return true;
        }

        /// <summary>
        /// Возвращает сегменты внешнего контура помещения. Границы берутся по грани
        /// отделки основы (Finish), чтобы отделка встала вплотную к базовой стене.
        /// </summary>
        private IList<BoundarySegment> GetOuterBoundarySegments(Room room)
        {
            var options = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };
            var loops = room.GetBoundarySegments(options);
            if (loops == null || loops.Count == 0)
            {
                Logger.Warning("[RoomFinishWalls] GetBoundarySegments вернул пустой результат");
                return new List<BoundarySegment>();
            }
            Logger.Debug($"[RoomFinishWalls] Контуры | Всего={loops.Count} | Внешний сегментов={loops[0].Count} | Внутренних пропущено={loops.Count - 1}");
            if (loops.Count > 1)
                DebugWindow.AddRow($"Внутренних контуров (ниши/колонны) пропущено: {loops.Count - 1}");
            return loops[0];
        }

        /// <summary>
        /// Два прохода: создание всех стен со сдвигом внутрь помещения,
        /// затем Regenerate и ориентация/соединение.
        /// </summary>
        private void CreateAndJoinFinishes(Document doc, CommandInputs inputs, IList<BoundarySegment> segments)
        {
            var levelId = inputs.Room.Level.Id;

            // Отделка стартует от пола (уровня помещения), а не из «Смещение снизу» помещения.
            double baseOffset = 0.0;

            // Половина толщины отделки — на столько сдвигаем стену внутрь, чтобы её
            // внешняя грань легла ровно на внутреннюю грань стены-основы без зазора.
            var wallType = (WallType)doc.GetElement(inputs.WallTypeId);
            double halfThickness = wallType.Width / 2.0;

            Logger.Info($"[RoomFinishWalls] Старт создания | Сегментов={segments.Count} | LevelId={levelId.GetIdValue()} | BaseOffsetFt={baseOffset:F4} | HeightFt={inputs.HeightFeet:F4} | HalfThicknessFt={halfThickness:F4}");

            var created = new List<FinishWallContext>();
            foreach (var segment in segments)
            {
                var context = TryCreateFinishWall(doc, inputs, segment, levelId, baseOffset, halfThickness);
                if (context != null) created.Add(context);
            }

            doc.Regenerate();
            foreach (var context in created)
            {
                OrientWallIntoRoom(context);
                JoinWithBaseWall(doc, context);
            }
            JoinFinishNeighbors(doc, created);
        }
        /// <summary>
        /// Соединяет соседние стены отделки (соседние сегменты контура сходятся в углах).
        /// Это убирает перекрытие/задвоение геометрии на углах. Непересекающиеся пары
        /// (например, через пропущенный сегмент) просто не соединяются.
        /// </summary>
        private void JoinFinishNeighbors(Document doc, List<FinishWallContext> created)
        {
            if (created.Count < 2) return;

            for (int i = 0; i < created.Count; i++)
            {
                var a = created[i].FinishWall;
                var b = created[(i + 1) % created.Count].FinishWall; // замыкаем контур
                try
                {
                    if (JoinGeometryUtils.AreElementsJoined(doc, a, b)) continue;
                    JoinGeometryUtils.JoinGeometry(doc, a, b);
                    _cornerJoined++;
                    Logger.Debug($"[RoomFinishWalls] Отделка соединена в углу | A={a.Id.GetIdValue()} | B={b.Id.GetIdValue()}");
                }
                catch (Exception ex)
                {
                    _cornerFailed++;
                    Logger.Debug($"[RoomFinishWalls] Соседние стены не соединены (не пересекаются) | A={a.Id.GetIdValue()} | B={b.Id.GetIdValue()} | {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Создаёт одну стену отделки на сегменте и сдвигает её внутрь помещения на половину
        /// толщины. Пропускает нулевые/нелинейные сегменты и границы, заданные не стеной.
        /// </summary>
        private FinishWallContext TryCreateFinishWall(
            Document doc, CommandInputs inputs, BoundarySegment segment,
            ElementId levelId, double baseOffset, double halfThickness)
        {
            var curve = segment.GetCurve();
            string info = DescribeCurve(curve);

            if (curve == null || curve.Length < MinSegmentLength)
            {
                Skip($"сегмент нулевой длины ({info})");
                return null;
            }
            if (!(curve is Line) && !(curve is Arc))
            {
                Skip($"сегмент не линия/дуга ({curve.GetType().Name})");
                return null;
            }
            var baseWall = doc.GetElement(segment.ElementId) as Wall;
            if (baseWall == null)
            {
                string reason = segment.ElementId.GetIdValue() < 0
                    ? "линия разделения помещения"
                    : DescribeElement(doc.GetElement(segment.ElementId));
                Skip($"граница не стена: {reason} | {info}");
                return null;
            }

            try
            {
                // Location Line оставляем по умолчанию (осевая). Менять WALL_KEY_REF_PARAM
                // после создания бессмысленно — геометрию он не двигает.
                var wall = Wall.Create(doc, curve, inputs.WallTypeId, levelId,
                    inputs.HeightFeet, baseOffset, false, false);

                var normal = ComputeNormalIntoRoom(inputs.Room, curve);

                // Сдвиг внутрь помещения на половину толщины: внешняя грань отделки
                // встаёт вплотную к внутренней грани основы, зазора нет.
                ElementTransformUtils.MoveElement(doc, wall.Id, normal * halfThickness);

                _created++;
                Logger.Info($"[RoomFinishWalls] Стена создана и сдвинута | Id={wall.Id.GetIdValue()} | BaseWallId={baseWall.Id.GetIdValue()} | Сдвиг={RevitCompatExtensions.InternalToMillimeters(halfThickness):F0} мм | {info}");
                return new FinishWallContext
                {
                    FinishWall = wall,
                    BaseWall = baseWall,
                    NormalIntoRoom = normal,
                    SegmentInfo = info
                };
            }
            catch (Exception ex)
            {
                _errors++;
                Logger.Exception(ex, $"[RoomFinishWalls] Ошибка создания стены отделки | BaseWallId={baseWall.Id.GetIdValue()} | {info}");
                _problemRows.Add($"Не создана стена у основы Id={baseWall.Id.GetIdValue()}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Вычисляет нормаль сегмента, направленную внутрь помещения,
        /// пробой точки через IsPointInRoom; fallback — направление на центр помещения.
        /// </summary>
        private XYZ ComputeNormalIntoRoom(Room room, Curve curve)
        {
            var mid = curve.Evaluate(0.5, true);
            var tangent = curve.ComputeDerivatives(0.5, true).BasisX.Normalize();
            var normal = tangent.CrossProduct(XYZ.BasisZ).Normalize();

            var roomBase = (room.Location as LocationPoint)?.Point ?? mid;
            var probe = new XYZ(mid.X, mid.Y, roomBase.Z + 0.01); // ~3 мм над базой — внутри объёма
            const double eps = 0.01;

            if (room.IsPointInRoom(probe + normal * eps)) return normal;
            if (room.IsPointInRoom(probe - normal * eps)) return -normal;

            Logger.Warning("[RoomFinishWalls] IsPointInRoom не определил сторону, используется направление на центр помещения");
            var toCenter = new XYZ(roomBase.X - mid.X, roomBase.Y - mid.Y, 0);
            return toCenter.DotProduct(normal) >= 0 ? normal : -normal;
        }

        /// <summary>Разворачивает стену так, чтобы тело лежало внутри помещения.</summary>
        private void OrientWallIntoRoom(FinishWallContext context)
        {
            var wall = context.FinishWall;
            // При Location Line = внешняя грань тело стены лежит против Orientation.
            if (wall.Orientation.DotProduct(context.NormalIntoRoom) > 0)
            {
                wall.Flip();
                Logger.Debug($"[RoomFinishWalls] Стена развёрнута внутрь помещения | Id={wall.Id.GetIdValue()}");
            }
        }

        /// <summary>
        /// Соединяет геометрию отделки с базовой стеной — за счёт этого проёмы
        /// дверей/окон основы вырезаются и в отделке. Отказ соединения не фатален.
        /// </summary>
        private void JoinWithBaseWall(Document doc, FinishWallContext context)
        {
            try
            {
                if (!JoinGeometryUtils.AreElementsJoined(doc, context.BaseWall, context.FinishWall))
                    JoinGeometryUtils.JoinGeometry(doc, context.BaseWall, context.FinishWall);
                _joined++;
                Logger.Debug($"[RoomFinishWalls] Геометрия соединена | Finish={context.FinishWall.Id.GetIdValue()} | Base={context.BaseWall.Id.GetIdValue()}");
            }
            catch (Exception ex)
            {
                _joinFailed++;
                Logger.Warning($"[RoomFinishWalls] Не удалось соединить геометрию | Finish={context.FinishWall.Id.GetIdValue()} | Base={context.BaseWall.Id.GetIdValue()} | Причина={ex.Message}");
                _problemRows.Add($"Стена Id={context.FinishWall.Id.GetIdValue()} создана, но не соединена с основой Id={context.BaseWall.Id.GetIdValue()}: {ex.Message}");
            }
        }

        private void Skip(string reason)
        {
            _skipped++;
            Logger.Warning($"[RoomFinishWalls] Сегмент пропущен | Причина={reason}");
            _problemRows.Add("Пропуск: " + reason);
        }

        private Result Fail(ref string message, string text)
        {
            Logger.Error($"[RoomFinishWalls] {text}");
            DebugWindow.AddRow($"ОШИБКА: {text}");
            message = text;
            return Result.Failed;
        }

        private static string DescribeCurve(Curve curve) =>
            curve == null ? "Curve=null"
                          : $"{curve.GetType().Name}, L={RevitCompatExtensions.InternalToMillimeters(curve.Length):F0} мм";

        private static string DescribeElement(Element e) =>
            e == null ? "элемент не найден" : $"{e.Category?.Name ?? "?"} Id={e.Id.GetIdValue()}";

        /// <summary>
        /// Итоговый отчёт через DebugWindow. Вызывается в finally при любом исходе;
        /// собственная ошибка не должна скрывать исходный результат команды.
        /// </summary>
        private void ShowReportSafely()
        {
            try
            {
                DebugWindow.AddRow("--------------------------------");
                DebugWindow.AddRow($"Найдено сегментов: {_segmentsFound}");
                DebugWindow.AddRow($"Создано стен отделки: {_created}");
                DebugWindow.AddRow($"Соединено с основой: {_joined}");
                DebugWindow.AddRow($"Угловых соединений отделки: {_cornerJoined}");
                DebugWindow.AddRow($"Не соединено: {_joinFailed}");
                DebugWindow.AddRow($"Пропущено сегментов: {_skipped}");
                DebugWindow.AddRow($"Ошибок создания: {_errors}");
                foreach (var row in _problemRows) DebugWindow.AddRow("• " + row);
                DebugWindow.AddRow("--------------------------------");

                string total;
                if (_errors > 0 || _created == 0 && _segmentsFound > 0)
                    total = "ИТОГ: выполнение завершено с ошибками";
                else if (_joinFailed > 0 || _skipped > 0)
                    total = "ИТОГ: выполнено частично, см. строки выше";
                else if (_created > 0)
                    total = "ИТОГ: отделка создана успешно";
                else
                    total = "ИТОГ: операция не выполнялась (отмена или нет данных)";
                DebugWindow.AddRow(total);
                DebugWindow.AddRow($"Лог: {_logPath}");
                DebugWindow.Show("Отделка стен по границам помещения");
            }
            catch (Exception ex)
            {
                Logger.Exception(ex, "[RoomFinishWalls] Ошибка формирования итогового отчёта");
            }
        }

        /// <summary>Входные данные, собранные до открытия транзакции.</summary>
        private class CommandInputs
        {
            public Room Room;
            public ElementId WallTypeId;
            public double HeightFeet;
        }

        /// <summary>Созданная стена отделки и контекст для ориентации/соединения.</summary>
        private class FinishWallContext
        {
            public Wall FinishWall;
            public Wall BaseWall;
            public XYZ NormalIntoRoom;
            public string SegmentInfo;
        }

        /// <summary>Фильтр выбора: только помещения.</summary>
        private class RoomSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element element) => element is Room;
            public bool AllowReference(Reference reference, XYZ position) => false;
        }
    }
}

namespace RoomFinishWalls
{
    /// <summary>Элемент списка типов стен: Id + отображаемая строка.</summary>
    public class WallTypeListItem
    {
        public ElementId Id { get; }
        public string Display { get; }

        public WallTypeListItem(ElementId id, string display)
        {
            Id = id;
            Display = display;
        }

        public override string ToString() => Display;
    }

    /// <summary>
    /// Форма выбора типа стены отделки и единиц числового параметра «Полная высота».
    /// Собрана вручную в одном классе по правилам проекта (без Designer.cs).
    /// </summary>
    public class WallTypeSelectionForm : Form
    {
        public ListBox LstWallTypes { get; private set; }
        public ComboBox CmbNumberUnits { get; private set; }
        public Button BtnOk { get; private set; }
        public Button BtnCancel { get; private set; }
        public Label LblStatus { get; private set; }

        /// <summary>true — числовой параметр «Полная высота» трактуется как миллиметры.</summary>
        public bool NumberParameterIsMillimeters => CmbNumberUnits.SelectedIndex == 1;

        public WallTypeSelectionForm(List<WallTypeListItem> wallTypes)
        {
            SetupForm();
            SetupControls();
            LstWallTypes.Items.AddRange(wallTypes.ToArray());
            if (LstWallTypes.Items.Count > 0) LstWallTypes.SelectedIndex = 0;
            SetStatus($"Загружено типов стен: {LstWallTypes.Items.Count}");
        }

        private void SetupForm()
        {
            Text = "Отделка стен по границам помещения";
            Font = new Font("Segoe UI", 9F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            ClientSize = new Size(560, 440);
        }

        private void SetupControls()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(10)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // заголовок
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // список типов
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // единицы
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // подсказка
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // кнопки
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // статус

            root.Controls.Add(new Label
            {
                Text = "Тип стены отделки (базовые стены):",
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            }, 0, 0);

            LstWallTypes = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
            LstWallTypes.SelectedIndexChanged += (s, e) => SetStatus($"Выбрано: {LstWallTypes.SelectedItem}");
            root.Controls.Add(LstWallTypes, 0, 1);

            var unitsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0, 8, 0, 0)
            };
            unitsPanel.Controls.Add(new Label
            {
                Text = "«Полная высота» — число в:",
                AutoSize = true,
                Margin = new Padding(0, 6, 6, 0)
            });
            CmbNumberUnits = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
            CmbNumberUnits.Items.AddRange(new object[] { "Метрах", "Миллиметрах" });
            CmbNumberUnits.SelectedIndex = 0;
            unitsPanel.Controls.Add(CmbNumberUnits);
            root.Controls.Add(unitsPanel, 0, 2);

            root.Controls.Add(new Label
            {
                Text = "Единицы применяются, только если параметр «Полная высота» имеет тип «Число».",
                AutoSize = true,
                ForeColor = Color.Gray,
                Margin = new Padding(0, 2, 0, 0)
            }, 0, 3);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                Margin = new Padding(0, 10, 0, 0)
            };
            BtnCancel = new Button { Text = "Отмена", Width = 110, Height = 30, DialogResult = DialogResult.Cancel };
            BtnOk = new Button { Text = "Создать отделку", Width = 150, Height = 30 };
            BtnOk.Click += OnOkClick;
            buttons.Controls.Add(BtnCancel);
            buttons.Controls.Add(BtnOk);
            root.Controls.Add(buttons, 0, 4);

            LblStatus = new Label
            {
                Dock = DockStyle.Fill,
                Height = 22,
                Padding = new Padding(5, 4, 0, 0),
                BackColor = Color.LightYellow,
                ForeColor = Color.DarkBlue,
                Text = "Готов",
                Margin = new Padding(0, 8, 0, 0)
            };
            root.Controls.Add(LblStatus, 0, 5);

            Controls.Add(root);
            AcceptButton = BtnOk;
            CancelButton = BtnCancel;
        }

        /// <summary>Обновляет строку состояния внизу формы.</summary>
        public void SetStatus(string message) => LblStatus.Text = message;

        private void OnOkClick(object sender, EventArgs e)
        {
            if (LstWallTypes.SelectedItem == null)
            {
                SetStatus("Выберите тип стены");
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}



namespace RoomFinishWalls
{
    /// <summary>
    /// Кросс-версионные обёртки Revit API (2020–2025, одна DLL на все версии).
    /// Изменённые члены API вызываются через рефлексию с кэшированием,
    /// чтобы не получить MissingMethodException в другой версии Revit.
    /// </summary>
    public static class RevitCompatExtensions
    {
        private static readonly object _initLock = new object();

        private static bool _idInitialized;
        private static PropertyInfo _valueProp;   // ElementId.Value (Revit 2024+)
        private static PropertyInfo _intProp;     // ElementId.IntegerValue (Revit <= 2023)

        private static bool _unitsInitialized;
        private static MethodInfo _toInternalNew;    // UnitUtils.ConvertToInternalUnits(double, ForgeTypeId)
        private static MethodInfo _toInternalOld;    // UnitUtils.ConvertToInternalUnits(double, DisplayUnitType)
        private static MethodInfo _fromInternalNew;
        private static MethodInfo _fromInternalOld;
        private static object _mmForgeUnit;          // UnitTypeId.Millimeters
        private static object _mmDisplayUnit;        // DisplayUnitType.DUT_MILLIMETERS

        private static bool _specInitialized;
        private static MethodInfo _getDataTypeMethod;   // Definition.GetDataType() (Revit 2022+)
        private static PropertyInfo _parameterTypeProp; // Definition.ParameterType (Revit <= 2021)
        private static object _lengthSpec;              // SpecTypeId.Length

        /// <summary>
        /// Безопасно возвращает числовое значение ElementId для любой версии Revit. null → -1.
        /// </summary>
        public static long GetIdValue(this ElementId id)
        {
            if (id == null) return -1;
            InitId(id.GetType());

            if (_valueProp != null)
            {
                var val = _valueProp.GetValue(id, null);
                if (val is long l) return l;
                if (val is int i) return i;
            }
            if (_intProp != null)
            {
                var val = _intProp.GetValue(id, null);
                if (val is int i) return i;
            }
            return id.GetHashCode(); // последний fallback
        }

        /// <summary>
        /// Определяет, имеет ли параметр тип данных «Длина» (значение AsDouble — внутренние футы).
        /// Revit 2022+: GetDataType() == SpecTypeId.Length; старше: ParameterType == Length.
        /// </summary>
        public static bool IsLengthParameter(Definition definition)
        {
            if (definition == null) return false;
            InitSpec(definition.GetType());

            if (_getDataTypeMethod != null && _lengthSpec != null)
            {
                var dataType = _getDataTypeMethod.Invoke(definition, null);
                bool isLength = Equals(dataType, _lengthSpec);
                Logger.Debug($"[RevitCompat] GetDataType()={dataType} | IsLength={isLength}");
                return isLength;
            }
            if (_parameterTypeProp != null)
            {
                var pt = _parameterTypeProp.GetValue(definition, null);
                bool isLength = pt != null && pt.ToString() == "Length";
                Logger.Debug($"[RevitCompat] ParameterType={pt} | IsLength={isLength}");
                return isLength;
            }
            Logger.Warning("[RevitCompat] Тип данных параметра не определён, значение трактуется как длина (футы)");
            return true;
        }

        /// <summary>
        /// Миллиметры → внутренние единицы длины (футы) для любой версии Revit.
        /// </summary>
        public static double MillimetersToInternal(double millimeters)
        {
            InitUnits();
            if (_toInternalNew != null && _mmForgeUnit != null)
                return (double)_toInternalNew.Invoke(null, new object[] { millimeters, _mmForgeUnit });
            if (_toInternalOld != null && _mmDisplayUnit != null)
                return (double)_toInternalOld.Invoke(null, new object[] { millimeters, _mmDisplayUnit });
            return millimeters / 304.8; // точный fallback: 1 фут = 304.8 мм
        }

        /// <summary>
        /// Внутренние единицы длины (футы) → миллиметры для любой версии Revit.
        /// </summary>
        public static double InternalToMillimeters(double feet)
        {
            InitUnits();
            if (_fromInternalNew != null && _mmForgeUnit != null)
                return (double)_fromInternalNew.Invoke(null, new object[] { feet, _mmForgeUnit });
            if (_fromInternalOld != null && _mmDisplayUnit != null)
                return (double)_fromInternalOld.Invoke(null, new object[] { feet, _mmDisplayUnit });
            return feet * 304.8;
        }

        /// <summary>Кэширует PropertyInfo для числового значения ElementId (один раз).</summary>
        private static void InitId(Type idType)
        {
            if (_idInitialized) return;
            lock (_initLock)
            {
                if (_idInitialized) return;
                _valueProp = idType.GetProperty("Value");
                _intProp = idType.GetProperty("IntegerValue");
                _idInitialized = true;
                Logger.Debug($"[RevitCompat] ElementId: Value={_valueProp != null} | IntegerValue={_intProp != null}");
            }
        }

        /// <summary>Кэширует способы определения типа данных параметра (один раз).</summary>
        private static void InitSpec(Type definitionType)
        {
            if (_specInitialized) return;
            lock (_initLock)
            {
                if (_specInitialized) return;
                var asm = typeof(BuiltInParameter).Assembly;
                _getDataTypeMethod = definitionType.GetMethod("GetDataType", Type.EmptyTypes);
                if (_getDataTypeMethod != null)
                {
                    var specType = asm.GetType("Autodesk.Revit.DB.SpecTypeId");
                    _lengthSpec = specType?
                        .GetProperty("Length", BindingFlags.Public | BindingFlags.Static)?
                        .GetValue(null, null);
                }
                _parameterTypeProp = definitionType.GetProperty("ParameterType");
                _specInitialized = true;
                Logger.Debug($"[RevitCompat] Spec: GetDataType={_getDataTypeMethod != null} | SpecTypeId.Length={_lengthSpec != null} | ParameterType={_parameterTypeProp != null}");
            }
        }

        /// <summary>Кэширует методы конвертации единиц (один раз), новый API приоритетнее.</summary>
        private static void InitUnits()
        {
            if (_unitsInitialized) return;
            lock (_initLock)
            {
                if (_unitsInitialized) return;
                var asm = typeof(BuiltInParameter).Assembly;
                var utils = typeof(UnitUtils);

                var forgeType = asm.GetType("Autodesk.Revit.DB.ForgeTypeId");
                if (forgeType != null)
                {
                    _toInternalNew = utils.GetMethod("ConvertToInternalUnits", new[] { typeof(double), forgeType });
                    _fromInternalNew = utils.GetMethod("ConvertFromInternalUnits", new[] { typeof(double), forgeType });
                    var unitTypeId = asm.GetType("Autodesk.Revit.DB.UnitTypeId");
                    _mmForgeUnit = unitTypeId?
                        .GetProperty("Millimeters", BindingFlags.Public | BindingFlags.Static)?
                        .GetValue(null, null);
                }
                var dutType = asm.GetType("Autodesk.Revit.DB.DisplayUnitType");
                if (dutType != null && dutType.IsEnum)
                {
                    _toInternalOld = utils.GetMethod("ConvertToInternalUnits", new[] { typeof(double), dutType });
                    _fromInternalOld = utils.GetMethod("ConvertFromInternalUnits", new[] { typeof(double), dutType });
                    _mmDisplayUnit = Enum.Parse(dutType, "DUT_MILLIMETERS");
                }
                _unitsInitialized = true;
                Logger.Debug($"[RevitCompat] Units: новый API={_toInternalNew != null && _mmForgeUnit != null} | legacy API={_toInternalOld != null} | fallback=константа 304.8");
            }
        }
    }
}