import SwiftUI

/// 任务列表单趟 O(N) 分桶快照：一次合集聚合与排序同时生成 4 个筛选桶及顶栏状态标志，避免每帧重复计算。
struct TaskDisplaySnapshot {
    let revision: UInt64
    let allItems: [TaskDisplayItem]
    let activeItems: [TaskDisplayItem]
    let completedItems: [TaskDisplayItem]
    let failedItems: [TaskDisplayItem]
    let hasAnyActive: Bool
    let hasAnyResumable: Bool
    let completedRecordCount: Int

    static func build(from tasks: [DownloadTask], revision: UInt64 = 0) -> TaskDisplaySnapshot {
        var groups: [String: [DownloadTask]] = [:]
        var ordered: [TaskDisplayItem] = []
        ordered.reserveCapacity(tasks.count)

        var hasActive = false
        var hasResumable = false
        var completedRecords = 0

        for task in tasks {
            switch task.status {
            case .pending, .analyzing, .downloading, .processing:
                hasActive = true
            case .paused, .failed, .cancelled:
                hasResumable = true
            case .completed:
                completedRecords += 1
            case .waitingForAuth:
                break
            }

            let cid = task.collectionId ?? ""
            if cid.isEmpty {
                ordered.append(.single(task: task))
            } else {
                if groups[cid] == nil {
                    ordered.append(.collection(collectionId: cid, collectionTitle: task.collectionTitle ?? task.title, tasks: []))
                }
                groups[cid, default: []].append(task)
            }
        }

        var all: [TaskDisplayItem] = []
        var active: [TaskDisplayItem] = []
        var completed: [TaskDisplayItem] = []
        var failed: [TaskDisplayItem] = []
        all.reserveCapacity(ordered.count)

        for item in ordered {
            switch item {
            case .single(let task):
                let entry = TaskDisplayItem.single(task: task)
                all.append(entry)
                switch task.status {
                case .pending, .analyzing, .downloading, .processing, .paused:
                    active.append(entry)
                case .completed:
                    completed.append(entry)
                case .failed, .waitingForAuth, .cancelled:
                    failed.append(entry)
                }
            case .collection(let cid, let title, _):
                guard var episodes = groups.removeValue(forKey: cid), !episodes.isEmpty else { continue }
                episodes.sort { $0.episodeIndex < $1.episodeIndex }
                let entry = TaskDisplayItem.collection(collectionId: cid, collectionTitle: title, tasks: episodes)
                all.append(entry)
                var colActive = false
                var colAllDone = true
                var colFailed = false
                for ep in episodes {
                    switch ep.status {
                    case .pending, .analyzing, .downloading, .processing, .paused:
                        colActive = true
                        colAllDone = false
                    case .completed:
                        break
                    case .failed, .waitingForAuth, .cancelled:
                        colFailed = true
                        colAllDone = false
                    }
                }
                if colActive { active.append(entry) }
                if colAllDone { completed.append(entry) }
                if colFailed { failed.append(entry) }
            }
        }

        return TaskDisplaySnapshot(
            revision: revision,
            allItems: all,
            activeItems: active,
            completedItems: completed,
            failedItems: failed,
            hasAnyActive: hasActive,
            hasAnyResumable: hasResumable,
            completedRecordCount: completedRecords
        )
    }
}

// 普通引用缓存不发布变更，避免同一任务版本在 body 和 onChange 中各做一次分组。
final class TaskDisplaySnapshotCache {
    private var snapshot: TaskDisplaySnapshot?

    func value(revision: UInt64, tasks: @autoclosure () -> [DownloadTask]) -> TaskDisplaySnapshot {
        if let snapshot = snapshot, snapshot.revision == revision { return snapshot }
        let next = TaskDisplaySnapshot.build(from: tasks(), revision: revision)
        snapshot = next
        return next
    }
}

struct TaskBatchSelection {
    private let items: [TaskDisplayItem]

    init(items: [TaskDisplayItem], ids: Set<String>) {
        self.items = ids.isEmpty ? [] : items.filter { ids.contains($0.id) }
    }

    var count: Int { items.count }
    var canSave: Bool { items.contains { Self.members($0).contains(where: Self.savable) } }

    // 合集按卡片计数，仅在用户执行操作时展开分集。
    var tasks: [DownloadTask] { items.flatMap(Self.members) }
    var savableTasks: [DownloadTask] { items.flatMap { Self.members($0).filter(Self.savable) } }

    private static func members(_ item: TaskDisplayItem) -> [DownloadTask] {
        switch item {
        case .single(let task): return [task]
        case .collection(_, _, let tasks): return tasks
        }
    }

    private static func savable(_ task: DownloadTask) -> Bool {
        task.status == .completed && task.localFilePath != nil && task.downloadType != .audioOnly && task.downloadType != .imageZip
    }
}

@MainActor
struct TasksView: View {
    private enum TaskFilter: Int, CaseIterable, Identifiable {
        case all = 0
        case active = 1
        case completed = 2
        case failed = 3

        var id: Int { rawValue }

        var titleKey: String {
            switch self {
            case .all: return "全部"
            case .active: return "进行中"
            case .completed: return "已完成"
            case .failed: return "失败"
            }
        }
    }

    @EnvironmentObject private var manager: DownloadManager
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @AppStorage("omni.language") private var language = "system"

    @State private var filter: TaskFilter = .all
    @State private var isSelecting = false
    @State private var selectedItemIds = Set<String>()
    @State private var undoRecords: [DownloadManager.RemovedTaskRecord] = []
    @State private var undoMessage = ""
    @State private var undoTimerTask: Task<Void, Never>?
    @State private var infoToast = ""
    @State private var infoTimerTask: Task<Void, Never>?
    @State private var batchSaving = false
    @State private var snapshotCache = TaskDisplaySnapshotCache()
    @Namespace private var filterNamespace

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        let snapshot = snapshotCache.value(revision: manager.tasksRevision, tasks: manager.tasks)
        let allItems = snapshot.allItems
        let activeItems = snapshot.activeItems
        let completedItems = snapshot.completedItems
        let failedItems = snapshot.failedItems
        let hasAnyActive = snapshot.hasAnyActive
        let hasAnyResumable = snapshot.hasAnyResumable
        let completedRecordCount = snapshot.completedRecordCount
        let currentItems: [TaskDisplayItem] = {
            switch filter {
            case .all: return allItems
            case .active: return activeItems
            case .completed: return completedItems
            case .failed: return failedItems
            }
        }()

        let counts: [TaskFilter: Int] = [
            .all: allItems.count,
            .active: activeItems.count,
            .completed: completedItems.count,
            .failed: failedItems.count
        ]

        OmniNavigationContainer {
            ZStack(alignment: .bottom) {
                OmniPalette.background.ignoresSafeArea()

                VStack(spacing: 10) {

                    HStack(spacing: 8) {
                        Text(L("任务"))
                            .font(.system(size: 30, weight: .bold))
                            .foregroundColor(OmniPalette.onSurface)
                            .accessibilityAddTraits(.isHeader)

                        Spacer(minLength: 8)

                        if hasAnyActive || hasAnyResumable {
                            headerCapsuleButton(
                                title: L(hasAnyActive ? "全部暂停" : "全部继续"),
                                icon: hasAnyActive ? "pause.fill" : "play.fill"
                            ) {
                                if hasAnyActive {
                                    manager.pauseAll()
                                } else {
                                    manager.resumeAll()
                                }
                            }
                        }

                        if !allItems.isEmpty {
                            headerCapsuleButton(
                                title: L(isSelecting ? "完成" : "多选"),
                                icon: isSelecting ? "checkmark" : "checkmark.circle",
                                active: isSelecting
                            ) {
                                withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                                    isSelecting.toggle()
                                    if !isSelecting { selectedItemIds.removeAll() }
                                }
                            }
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.top, 8)
                    .omniResponsiveWidth(720)

                    HStack(spacing: 8) {
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 6) {
                                ForEach(TaskFilter.allCases) { item in
                                    let isSelected = filter == item
                                    let count = counts[item] ?? 0
                                    Button {
                                        guard filter != item else { return }
                                        OmniHaptics.selection()
                                        filter = item
                                    } label: {
                                        HStack(spacing: 4) {
                                            Text(L(item.titleKey))
                                                .font(.caption.weight(isSelected ? .semibold : .medium))
                                            if count > 0 {
                                                Text("\(count)")
                                                    .font(.caption2.monospacedDigit().weight(.semibold))
                                                    .opacity(isSelected ? 0.85 : 0.72)
                                                    .omniNumericTransition()
                                            }
                                        }
                                        .foregroundColor(isSelected ? OmniPalette.onPrimary : OmniPalette.secondary)
                                        .padding(.horizontal, 12)
                                        .frame(height: 30)
                                        .background {
                                            if isSelected && reduceMotion {
                                                Capsule().fill(OmniPalette.primary)
                                            } else if isSelected {
                                                Capsule()
                                                    .fill(OmniPalette.primary)
                                                    .matchedGeometryEffect(id: "omni.tasks.filter.pill", in: filterNamespace)
                                            } else {
                                                Capsule()
                                                    .fill(OmniPalette.surface)
                                            }
                                        }
                                        .overlay(
                                            Capsule().stroke(isSelected ? Color.clear : OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline))
                                        )
                                    }
                                    .buttonStyle(OmniFluidPressStyle())
                                }
                            }
                            .padding(.vertical, 1)
                            .animation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion), value: filter)
                        }
                        .frame(height: 34)

                        if completedRecordCount > 0 && !isSelecting {
                            Button {
                                OmniHaptics.lightTap()
                                let removed = manager.removeCompletedRecords()
                                if !removed.isEmpty {
                                    presentUndoToast(records: removed, message: OmniLocalization.fmt("已清除 %d 条已完成记录", removed.count))
                                }
                            } label: {
                                Text(L("清已完成"))
                                    .font(.caption.weight(.medium))
                                    .foregroundColor(OmniPalette.secondary)
                                    .padding(.horizontal, 10)
                                    .frame(height: 30)
                                    .background(OmniPalette.surface, in: Capsule())
                                    .overlay(Capsule().stroke(OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline)))
                            }
                            .buttonStyle(OmniFluidPressStyle())
                            .transition(.opacity)
                        }
                    }
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.horizontal, 16)
                    .omniResponsiveWidth(720)

                    if currentItems.isEmpty {
                        Spacer()
                        VStack(spacing: 10) {
                            Image(systemName: emptyIcon(for: filter))
                                .font(.system(size: 34, weight: .light))
                                .foregroundColor(OmniPalette.secondary.opacity(0.6))
                            Text(L(emptyText(for: filter)))
                                .font(.subheadline)
                                .foregroundColor(OmniPalette.secondary)
                        }
                        .padding(.bottom, 84)
                        Spacer()
                    } else {
                        ScrollView(showsIndicators: false) {
                            LazyVStack(spacing: 10) {
                                ForEach(currentItems) { item in
                                    switch item {
                                    case .single(let task):
                                        TaskCard(
                                            task: task,
                                            isSelecting: isSelecting,
                                            isSelected: selectedItemIds.contains(item.id),
                                            onToggleSelect: { toggleSelection(item.id) },
                                            onDirectRemove: { removeDirectly($0) },
                                            onNotice: { showInfoToast($0) }
                                        )
                                    case .collection(let cid, let title, let tasks):
                                        CollectionTaskCard(
                                            collectionId: cid,
                                            collectionTitle: title,
                                            tasks: tasks,
                                            isSelecting: isSelecting,
                                            isSelected: selectedItemIds.contains(item.id),
                                            onToggleSelect: { toggleSelection(item.id) },
                                            onDirectRemove: { removeDirectly($0) }
                                        )
                                    }
                                }
                            }
                            .padding(.horizontal, 16)
                            .padding(.top, 2)
                            .padding(.bottom, isSelecting ? 176 : 116)
                            .omniResponsiveWidth(720)
                        }
                        .id(filter)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)

                VStack(spacing: 8) {
                    if !infoToast.isEmpty {
                        HStack(spacing: 8) {
                            Image(systemName: "checkmark.circle.fill")
                                .font(.caption)
                                .foregroundColor(OmniPalette.success)
                            Text(infoToast)
                                .font(.caption.weight(.medium))
                                .foregroundColor(OmniPalette.onSurface)
                                .lineLimit(2)
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 10)
                        .omniLiquidGlass(in: Capsule(), shadowRadius: 12, shadowY: 4)
                        .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: 10)))
                    }

                    if !undoRecords.isEmpty {
                        undoToastBar
                            .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: 14)))
                    }

                    if isSelecting {
                        multiSelectBatchBar(currentItems: currentItems)
                            .transition(reduceMotion ? .opacity : .opacity.combined(with: .offset(y: 16)))
                    }
                }
                .padding(.horizontal, 16)
                .padding(.bottom, 76)
                .omniResponsiveWidth(720)
            }
            .omniHideNavigationBar()
        }
        .onChange(of: filter) { _ in
            if !selectedItemIds.isEmpty { selectedItemIds.formIntersection(currentItems.lazy.map(\.id)) }
        }
        .onChange(of: manager.tasksRevision) { _ in
            if !selectedItemIds.isEmpty { selectedItemIds.formIntersection(currentItems.lazy.map(\.id)) }
            if manager.tasks.isEmpty && isSelecting { isSelecting = false }
        }
        .onDisappear {
            undoTimerTask?.cancel()
            infoTimerTask?.cancel()
        }
    }

    // MARK: - 液态玻璃撤销胶囊（4.5s 自动关闭）

    private var undoToastBar: some View {
        HStack(spacing: 12) {
            Text(undoMessage)
                .font(.caption.weight(.medium))
                .foregroundColor(OmniPalette.onSurface)
                .lineLimit(1)

            Spacer(minLength: 8)

            Button {
                OmniHaptics.success()
                undoTimerTask?.cancel()
                let records = undoRecords
                withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                    undoRecords = []
                    undoMessage = ""
                }
                manager.restoreTaskRecords(records)
            } label: {
                Text(L("撤销"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.onPrimary)
                    .padding(.horizontal, 12)
                    .frame(minHeight: 28)
                    .background(OmniPalette.primary, in: Capsule())
            }
            .buttonStyle(OmniFluidPressStyle())
        }
        .padding(.leading, 14)
        .padding(.trailing, 8)
        .padding(.vertical, 8)
        .omniLiquidGlass(in: Capsule(), shadowRadius: 16, shadowY: 6)
    }

    // MARK: - 液态玻璃多选批量操作栏

    private func multiSelectBatchBar(currentItems: [TaskDisplayItem]) -> some View {
        let selection = TaskBatchSelection(items: currentItems, ids: selectedItemIds)
        let allSelected = !currentItems.isEmpty && selection.count == currentItems.count
        let canSave = selection.canSave

        return HStack(spacing: 10) {
            Button {
                OmniHaptics.selection()
                if allSelected {
                    selectedItemIds.removeAll()
                } else {
                    selectedItemIds = Set(currentItems.map(\.id))
                }
            } label: {
                Text(L(allSelected ? "取消全选" : "全选"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(OmniPalette.onSurface)
                    .padding(.horizontal, 10)
                    .frame(minHeight: 32)
                    .background(OmniPalette.surfaceVariant.opacity(0.8), in: Capsule())
            }
            .buttonStyle(OmniFluidPressStyle())

            Text(OmniLocalization.fmt("已选 %d 项", selection.count))
                .font(.caption.monospacedDigit().weight(.medium))
                .foregroundColor(OmniPalette.secondary)
                .omniNumericTransition()

            Spacer(minLength: 4)

            Button {
                saveBatchToPhotos(selection.savableTasks)
            } label: {
                Text(L(batchSaving ? "保存中" : "保存"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(canSave ? OmniPalette.onSurface : OmniPalette.secondary.opacity(0.45))
                    .padding(.horizontal, 12)
                    .frame(minHeight: 32)
                    .background(OmniPalette.surfaceVariant.opacity(0.85), in: Capsule())
            }
            .buttonStyle(OmniFluidPressStyle())
            .disabled(!canSave || batchSaving)

            Button {
                OmniHaptics.lightTap()
                removeDirectly(selection.tasks)
                withAnimation(OmniMotion.resolve(OmniMotion.microSpring, reduceMotion: reduceMotion)) {
                    selectedItemIds.removeAll()
                    isSelecting = false
                }
            } label: {
                Text(L("删除"))
                    .font(.caption.weight(.semibold))
                    .foregroundColor(selection.count == 0 ? OmniPalette.error.opacity(0.4) : OmniPalette.error)
                    .padding(.horizontal, 12)
                    .frame(minHeight: 32)
                    .background(OmniPalette.error.opacity(0.10), in: Capsule())
            }
            .buttonStyle(OmniFluidPressStyle())
            .disabled(selection.count == 0)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .omniLiquidGlass(in: RoundedRectangle(cornerRadius: OmniRadius.card, style: .continuous), shadowRadius: 16, shadowY: 6)
    }

    // MARK: - 辅助操作

    private func headerCapsuleButton(title: String, icon: String, active: Bool = false, action: @escaping () -> Void) -> some View {
        Button {
            OmniHaptics.lightTap()
            action()
        } label: {
            HStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 11, weight: .semibold))
                Text(title)
                    .font(.caption.weight(.semibold))
                    .lineLimit(1)
            }
            .foregroundColor(active ? OmniPalette.onPrimary : OmniPalette.onSurface)
            .padding(.horizontal, 10)
            .frame(minHeight: 30)
            .background(active ? OmniPalette.primary : OmniPalette.surface, in: Capsule())
            .overlay(Capsule().stroke(active ? Color.clear : OmniPalette.hairline, lineWidth: max(0.5, OmniRadius.hairline)))
        }
        .buttonStyle(OmniFluidPressStyle())
    }

    private func toggleSelection(_ id: String) {
        if !selectedItemIds.insert(id).inserted {
            selectedItemIds.remove(id)
        }
    }

    private func removeDirectly(_ tasksToRemove: [DownloadTask]) {
        let ids = Set(tasksToRemove.map(\.id))
        let removed = manager.removeTaskRecords(ids: ids)
        guard !removed.isEmpty else { return }
        let msg = removed.count == 1
            ? L("已移除 1 项任务")
            : OmniLocalization.fmt("已移除 %d 项任务", removed.count)
        presentUndoToast(records: removed, message: msg)
    }

    private func presentUndoToast(records: [DownloadManager.RemovedTaskRecord], message: String) {
        undoTimerTask?.cancel()
        withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
            undoRecords = records
            undoMessage = message
        }
        undoTimerTask = Task {
            try? await Task.sleep(nanoseconds: 4_500_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                undoRecords = []
                undoMessage = ""
            }
        }
    }

    private func showInfoToast(_ text: String) {
        infoTimerTask?.cancel()
        withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
            infoToast = text
        }
        infoTimerTask = Task {
            try? await Task.sleep(nanoseconds: 2_600_000_000)
            guard !Task.isCancelled else { return }
            withAnimation(OmniMotion.resolve(OmniMotion.largeTransition, reduceMotion: reduceMotion)) {
                infoToast = ""
            }
        }
    }

    private func saveBatchToPhotos(_ tasksToSave: [DownloadTask]) {
        guard !tasksToSave.isEmpty, !batchSaving else { return }
        batchSaving = true
        Task {
            defer { batchSaving = false }
            var saved = 0
            for task in tasksToSave {
                guard let path = task.localFilePath else { continue }
                let url = URL(fileURLWithPath: path)
                let isImage = [.image, .gif, .cover].contains(task.downloadType)
                do {
                    if isImage {
                        try await MediaSaver.shared.saveImageToAlbum(fileUrl: url)
                    } else {
                        try await MediaSaver.shared.saveVideoToAlbum(fileUrl: url)
                    }
                    saved += 1
                } catch {}
            }
            if saved > 0 {
                OmniHaptics.success()
                showInfoToast(OmniLocalization.fmt("已保存 %d 项到系统相册", saved))
            } else {
                OmniHaptics.warning()
                showInfoToast(L("未能保存到相册，请检查相册权限"))
            }
        }
    }

    private func emptyIcon(for filter: TaskFilter) -> String {
        switch filter {
        case .all: return "tray"
        case .active: return "arrow.down.circle"
        case .completed: return "checkmark.circle"
        case .failed: return "exclamationmark.circle"
        }
    }

    private func emptyText(for filter: TaskFilter) -> String {
        switch filter {
        case .all: return "暂无下载任务"
        case .active: return "暂无进行中任务"
        case .completed: return "暂无已完成任务"
        case .failed: return "暂无失败任务"
        }
    }
}
