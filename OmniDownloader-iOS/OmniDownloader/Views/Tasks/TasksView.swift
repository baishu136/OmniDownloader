import SwiftUI

/// 原生下载任务列表页：毛玻璃顶栏、滑动胶囊分段器、数值滚动与极简空状态。
@MainActor
struct TasksView: View {
    @EnvironmentObject private var manager: DownloadManager
    @AppStorage("omni.language") private var language = "system"
    @State private var selected = 0
    @State private var clearing = false

    private func L(_ text: String) -> String { OmniLocalization.text(text, language: language) }

    var body: some View {
        let (items, otherCount) = DownloadManager.taskList(manager.tasks, completed: selected == 1)
        let activeCount = selected == 1 ? otherCount : items.count
        let doneCount = selected == 1 ? items.count : otherCount

        OmniNavigationContainer {
            VStack(spacing: 12) {
                OmniTaskTabs(
                    selection: $selected,
                    titles: [
                        activeCount == 0 ? L("进行中") : "\(L("进行中")) (\(activeCount))",
                        doneCount == 0 ? L("已完成") : "\(L("已完成")) (\(doneCount))"
                    ]
                )
                .padding(.horizontal, 16)
                .padding(.top, 4)

                if items.isEmpty {
                    Spacer()
                    VStack(spacing: 10) {
                        Image(systemName: selected == 1 ? "checkmark.circle" : "tray")
                            .font(.system(size: 40, weight: .light))
                            .foregroundColor(OmniPalette.secondary.opacity(0.65))
                        Text(L(selected == 1 ? "暂无已完成任务" : "暂无下载任务"))
                            .font(.subheadline)
                            .foregroundColor(OmniPalette.secondary)
                    }
                    Spacer()
                } else {
                    ScrollView {
                        LazyVStack(spacing: 12) {
                            ForEach(items) { item in
                                switch item {
                                case .single(let task):
                                    TaskCard(task: task)
                                case .collection(let id, let title, let tasks):
                                    CollectionTaskCard(collectionId: id, collectionTitle: title, tasks: tasks)
                                }
                            }
                        }
                        .padding(.horizontal, 16)
                        .padding(.vertical, 6)
                        .padding(.bottom, 16)
                    }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            .background(OmniPalette.background.ignoresSafeArea())
            .navigationTitle(L("下载任务"))
            .navigationBarTitleDisplayMode(.large)
            .toolbar {
                ToolbarItem(placement: .navigationBarTrailing) {
                    Menu {
                        Button {
                            OmniHaptics.lightTap()
                            manager.pauseAll()
                        } label: {
                            Label(L("全部暂停"), systemImage: "pause.circle")
                        }
                        Button {
                            OmniHaptics.lightTap()
                            manager.resumeAll()
                        } label: {
                            Label(L("继续未完成任务"), systemImage: "play.circle")
                        }
                        Divider()
                        Button(role: .destructive) {
                            clearing = true
                        } label: {
                            Label(L("清空已完成记录"), systemImage: "trash")
                        }
                    } label: {
                        Image(systemName: "ellipsis.circle")
                            .font(.body)
                    }
                    .accessibilityLabel(L("任务操作"))
                }
            }
        }
        .confirmationDialog(L("清空已完成记录会保留已下载的文件"), isPresented: $clearing, titleVisibility: .visible) {
            Button(L("清空记录"), role: .destructive) { manager.clearCompletedTasks() }
            Button(L("取消"), role: .cancel) {}
        }
    }
}
