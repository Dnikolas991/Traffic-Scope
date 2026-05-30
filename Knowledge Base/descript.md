# Transit Scope 项目说明

## 项目目标

Transit Scope 是一个 `Cities: Skylines II` 模组。
它围绕"选择对象 -> 后端分析 -> 前端展示"这条链路工作，用于查看道路、轨道、建筑及其关联路径源的统计结果，并在必要时提供轻量级场景高亮。

当前项目重点是尽量贴近原版 `TrafficRoutesSystem` 的路径源匹配与分组逻辑，再把结果转换成模组自己的统计面板，而不是维护早期那套"当前流量 + future traffic"的独立口径。

## 目录结构

后端代码统一放在 `code/` 下，并按职责拆成五个并列目录：

- `code/Core`
  - 入口与基础运行能力。
  - 当前包含：
    - `Mod.cs`
    - `Logger.cs`

- `code/Selection`
  - 选择模式与选择驱动。
  - 当前包含：
    - `SelectionToolSystem.cs`
    - `SelectionSystem.cs`

- `code/Analysis`
  - 统计分析与模型定义。
  - 当前包含：
    - `TrafficFlowSystem.cs`
    - `RouteStatisticsPipeline.cs`
    - `RouteStatisticsModels.cs`

- `code/Presentation`
  - 世界表现与前后端桥接。
  - 当前包含：
    - `OverlaySystem.cs`
    - `UIBridgeSystem.cs`

- `code/Shared`
  - 共享工具与渲染辅助。
  - 当前包含：
    - `OverlayHelpers.cs`
    - `OverlayColors.cs`

前端代码位于 `UI/src/`：

- `index.tsx`
- `bindings.ts`
- `SelectionButton.tsx`
- `SelectionIcon.tsx`
- `StatsPanel.tsx`
- `routeStatsContracts.ts`
- `localization.ts`

## 职责划分

### Core

- `Mod.cs`
  - 模组入口。
  - 注册系统和更新阶段。
  - 当前注册的系统：`SelectionToolSystem` (ToolUpdate)、`SelectionSystem` (UIUpdate)、`OverlaySystem` (UIUpdate)、`UIBridgeSystem` (UIUpdate)。
  - `TrafficFlowSystem` 通过 `[UpdateInGroup(typeof(SimulationSystemGroup))]` 属性自动注册，不在 `OnLoad` 中手动注册。

- `Logger.cs`
  - 统一日志输出。

### Selection

- `SelectionToolSystem.cs`
  - 继承 `ToolBaseSystem`，管理选择模式。
  - 维护 hover、确认选择、取消选择。
  - 同时维护两类实体：
    - `display entity`：从射线命中直接获取的展示实体
    - `source entity`：供统计管线使用的分析起点
  - 支持两种选择类型：`Road`（道路/轨道，通过 `Edge` 组件识别）和 `Building`（建筑，通过 `Building` 或 `Transform` 组件识别）。
  - 进入选择模式时自动开启原版交通路线可见性，退出时按需恢复。
  - 悬停视觉委托：
    - **道路悬停**：由 `OverlaySystem` 绘制贝塞尔曲线覆盖层。
    - **建筑悬停**：模仿原版 `DefaultToolSystem.UpdateDefinitions` 管线，创建 `CreationDefinition + Updated + ObjectDefinition` 实体触发下游 `GenerateObjectsSystem` / `ApplyObjectsSystem`，由原版系统完整接管建筑悬停预览（含子物体、升级件等的完整覆盖）。变化检测通过 `m_LastHoveredBuilding` 避免每帧重建。
  - 确认选中后立即调用 `DestroyBuildingDefinitions()` 清除所有悬停定义实体，由原版接管选中视觉。
  - 射线配置：检测地面/高架/地下层 (`CollisionMask`)，网络+静态物体 (`TypeMask`)，覆盖 6 层交通网络 (`netLayerMask`)。
  - 公开属性：`HoveredEntity`、`HoveredKind`、`HoveredSourceEntity`、`SelectedEntity`、`SelectedKind`、`SelectedSourceEntity`、`HasNewSelection`、`IsSelecting`、`ShouldRenderHoverOverlay`、`ShouldRenderRoadHoverOverlay`、`HasConfirmedHoveredTarget`。

- `SelectionSystem.cs`
  - 继承 `GameSystemBase`，监听当前选择。
  - 驱动统计刷新（30 帧间隔，避免每帧重复计算）。
  - 有新的确认选择或选择变更时立即刷新，否则按间隔轮询。
  - 将快照通过 `UIBridgeSystem.PresentStats` 推送到前端。
  - 无效选择或无选中实体时自动清除表现状态。

### Analysis

- `TrafficFlowSystem.cs`
  - 统计门面，继承 `GameSystemBase`，使用 `[UpdateInGroup(typeof(SimulationSystemGroup))]`。
  - 持有当前快照 `CurrentSnapshot`。
  - 为表现层暴露 `CurrentRouteEdgeWeights`（道路边 → 权重映射），供 `OverlaySystem` 绘制流量热力颜色。
  - 通过内部 `RouteStatisticsPipeline` 实例执行统计。

- `RouteStatisticsPipeline.cs`
  - 统计核心实现，不继承任何基类，由 `TrafficFlowSystem` 持有和调用。
  - 主要流程：
    1. **构建目标集** (`BuildTargetSet`)：从选中实体出发，递归展开子对象、子网络、子区域、子车道、`SpawnLocation`、`Renter`、`AggregateElement`（支持按索引精确选取）、`ConnectedRoute`、`OutsideConnection`、`Attached` 父节点。
    2. **匹配路径源** (`CollectMatchedPathSources`)：通过 EntityQuery 扫描所有包含 `PathOwner` 或 `TrainCurrentLane` 的活跃实体，用 4 种匹配方式判断是否命中目标集：
       - `PathElementTarget`：路径元素的 target 在目标集中
       - `DirectTarget`：实体自身的 `Target` 组件命中
       - `CurrentLane`：当前所在车道命中（支持 Human/Car/Watercraft/Aircraft/Train 五种车类当前车道）
       - `NavigationLane`：导航车道命中（支持 Car/Watercraft/Aircraft/Train 四种导航车道缓冲区）
    3. **公共交通闸门**：对无 `TransformFrame` 但有 `CurrentVehicle` 的纯逻辑实体，需通过 `PublicTransport` 组件验证才纳入统计。
    4. **控制器去重**：按 `Controller` 组件去重，避免同一控制器被多次计入。
    5. **构建活跃源记录** (`BuildActiveSourceRecords`)：将选中实体自身、其载具、乘客、家庭成员及其载具、以及所有匹配的路径源转换为 `MatchedPathSourceRecord`，每条记录包含源实体、控制器、目的地、当前边、路径方式、剩余路径边列表和分类结果。
    6. **交通分类** (`ClassifyVisualizationKind`)：按优先级从高到低判断——人类 → 船只 → 飞机 → 火车 → 自行车 → 车类细分（公共服务 → 公共交通 → 货运 → 私家车兜底）。分类时检查候选实体列表（源实体自身、Controller、CurrentVehicle、CurrentVehicle 的 Controller），避免单一实体导致误判。
    7. **聚合** (`Aggregate`)：按 9 类可视化类型分组，桶内按路线归一化键值合并相同路线，桶内行按 `sourceCount` 降序排列，最终按固定顺序输出 9 个桶。

- `RouteStatisticsModels.cs`
  - 统计快照 (`RouteStatisticsSnapshot`)、中间记录 (`MatchedPathSourceRecord`)、前端 DTO (`RouteStatisticsPanelPayload`)。
  - 定义 `RouteVisualizationKind` 枚举（9 类）和 `RouteVisualizationKinds.Ordered` 固定输出顺序。
  - 包含 JSON 序列化逻辑（`DataContractJsonSerializer`）。

### Presentation

- `OverlaySystem.cs`
  - 仅负责绘制道路悬停高亮，不再参与路线统计覆盖层和建筑悬停。
  - 道路悬停：通过 `OverlayRenderSystem.Buffer` 绘制贝塞尔曲线填充+轮廓（颜色来自 `OverlayColors.MainFill` / `MainOutline`），根据 `EdgeGeometry` 计算道路视觉宽度。
  - 通过 `ShouldRenderHoverOverlay` 判断是否需要绘制，确认选中或已锁定时自动跳过。
  - 建筑悬停由原版 `GenerateObjectsSystem` / `ApplyObjectsSystem` 接管，不走 Overlay。

- `UIBridgeSystem.cs`
  - 继承 `UISystemBase`，负责前后端绑定。
  - 维护 3 个 Coui 值绑定：`isActive` (bool)、`hasStats` (bool)、`statsJson` (string)。
  - 维护 2 个触发器绑定：`toggle` (开启/关闭选择模式)、`confirm` (确认当前悬停为选中)。
  - `SyncBindings` 在每帧 `OnUpdate` 中执行，确保绑定状态与选择工具一致，无选中时自动清空面板。
  - 支持 `PresentStats`（推送面板 JSON）和 `ClearStats`（清空面板，含去重检查）。

### Shared

- `OverlayHelpers.cs`
  - 提供 Overlay 绘制辅助函数。
  - `DrawCurve`：绘制贝塞尔曲线覆盖层（填充+描边），使用 `StyleFlags.Projected`（世界空间投影）。
  - `DrawLine`：绘制 3D 线段，可指定是否世界空间投影。
  - `GetBuilding3DOutline`：基于 `Transform` 和局部 `Bounds3` 生成立方体 12 条边，支持扩展量参数。

- `OverlayColors.cs`
  - 管理 Overlay 颜色和尺寸常量。
  - 道路/路线颜色：`MainOutline`、`MainFill`、`RouteOutline`、`RouteFill`。
  - 道路/路线尺寸：`RoadOutlineWidth`、`RoadFillPadding`、`RoadOutlinePadding`、`RouteOutlineWidth`、`RoutePadding`。
  - 建筑常量：`BuildingOutlineWidth`、`BuildingExpand`。

## 设计约束

1. 后端是真实状态来源。
   - 目标集、路径源匹配、聚合结果都必须在后端完成。
   - 前端只能消费结果，不能自行修正统计口径。

2. 目录按职责并列，不搞特权目录。
   - 统计分析只是 `Analysis` 的一部分。
   - 选择、展示、共享能力与统计分析是同级模块。

3. 统计模型与统计流程分离。
   - 模型留在 `RouteStatisticsModels.cs`
   - 流程留在 `RouteStatisticsPipeline.cs`

4. Overlay 只是表现层。
   - 不允许让 Overlay 反向决定统计结果。
   - 选中视觉优先复用原版（通过 `ToolSystem.selected` 同步）。

5. 新功能必须先判断归属层级。
   - 入口注册放 `Core`
   - 选择逻辑放 `Selection`
   - 统计分析放 `Analysis`
   - 前端桥接与世界表现放 `Presentation`
   - 通用工具放 `Shared`

## 当前统计口径

当前统计实现基于原版 `TrafficRoutesSystem` 的逆向理解与项目对齐：

- 从选中实体构建 `TargetSet`（递归展开子结构、外部连接、租户、聚合元素等）
- 使用 `PathOwner / Target / CurrentLane / NavigationLane` 扫描 path sources（覆盖 Human/Car/Watercraft/Aircraft/Train 五种车类，共 7 种匹配方式）
- 对当前载具、乘客、家庭成员等直接关联 source 做追补
- 车类分类优先基于 ECS 组件存在性，而不是字符串匹配
- 车类分类使用统一入口函数 `ClassifyVisualizationKind`，按"人类→船只→飞机→火车→自行车→车类细分"的顺序判断
- 车类细分按"公共服务→公共交通→货运→私家车兜底"的优先级
- 分类时检查候选实体列表（源实体、Controller、CurrentVehicle、CurrentVehicle 的 Controller）
- 公共交通实体（无 `TransformFrame` 的纯逻辑实体）需通过 `PublicTransport` 闸门验证
- 控制器去重：有 `Controller` 组件的实体以控制器代替，按控制器去重
- 最终按 9 类可视化类型聚合：
  - `CargoFreight`
  - `PrivateCar`
  - `PublicTransport`
  - `PublicService`
  - `Watercraft`
  - `Aircraft`
  - `Train`
  - `Human`
  - `Bicycle`
- 每类统计不再设置 source 数量上限，所有匹配到的 source 都参与聚合

### 车辆分类规则

车类实体的分类优先级如下：

1. `PublicService`
   - 命中任一公共服务车辆组件时归类到公共服务：
   - `Ambulance`、`FireEngine`、`GarbageTruck`、`Hearse`、`MaintenanceVehicle`、`ParkMaintenanceVehicle`、`PoliceCar`、`PostVan`、`PrisonerTransport`、`RoadMaintenanceVehicle`、`WorkVehicle`

2. `PublicTransport`
   - 命中 `PublicTransport`、`PassengerTransport`、`Taxi`

3. `CargoFreight`
   - 命中 `CargoTransport`、`DeliveryTruck`、`GoodsDeliveryVehicle`

4. `PrivateCar`
   - 命中 `PersonalCar`
   - 或命中 `Car` 且不属于以上三类
   - 对没有明确车辆标签但落入车类路径的实体，安全回退到 `PrivateCar`

其余大类保持：

- `Watercraft`
- `Aircraft`
- `Train`
- `Human`
- `Bicycle`

### 分类候选实体

为了避免只检查单一实体导致误判，分类时会依次检查一组候选实体：

- 当前 `source entity`
- `Controller`
- `CurrentVehicle`
- `CurrentVehicle` 对应的 `Controller`

这样可以兼容路径源实体、控制器实体和当前载具实体之间的差异，同时保持分类逻辑集中、可维护、可扩展。

## UI 展示约定

- 前端只消费后端输出的 bucket，不自行推断统计类别
- 饼图使用 CSS `conic-gradient` 渲染，legend、tooltip 都以 `RouteVisualizationKind` 的固定顺序和本地化 key 为准
- `Car` 不再作为最终展示项出现，界面上只显示细分后的四类车流
- 前端百分比计算基于规范化后的 `calculatedTotal`，确保饼图完全填满 360 度

### 无流量显示规则

当 `matchedSourceCount == 0` 时：

- 后端仍然输出完整的 9 个 bucket，所有 `sourceCount = 0`
- 前端仍然显示完整饼图区域
- 饼图使用安全的占位渲染，不做除零计算
- 中央文案显示 `no traffic`
- legend 仍保留全部分类项
- 不允许出现 `null` 面板、`NaN`、`Infinity` 或空 legend 崩溃

## 前端实现细节

- `index.tsx`：挂载 `SelectionButton` 到 `GameTopLeft` 插槽
- `bindings.ts`：封装 `cs2/api` 的值绑定和触发器，导出 `isActiveBinding`、`hasStatsBinding`、`statsJsonBinding`、`toggleTransitScope`、`confirmTransitScope`
- `SelectionButton.tsx`：浮动按钮组件，使用 `useLayoutEffect` 计算锚点位置
- `SelectionIcon.tsx`：SVG 图标组件，根据激活状态切换颜色
- `StatsPanel.tsx`：统计面板，通过 `Portal` 渲染，使用 `conic-gradient` 饼图 + legend 列表布局，通过 `useMemo` 优化 JSON 解析和比例计算
- `routeStatsContracts.ts`：TypeScript 类型定义，与 C# DTO 保持契约一致
- `localization.ts`：本地化适配器，基于 `cs2/l10n` 的 `useLocalization` Hook 封装 `useTranslate`

## 构建与部署

常用命令：

```powershell
dotnet msbuild .\Transit Scope.csproj /t:Compile
```

```powershell
dotnet build .\Transit Scope.csproj
```

```powershell
cd .\UI
npm run build
```

说明：

- `dotnet build` 会走完整后处理与部署链路。
- UI webpack 会直接把前端产物写入本地 Mods 目录。
- 当前项目使用官方 `Mod.targets` 的默认部署行为，不要再覆盖同名部署目标。

## 维护建议

1. 先确定改动属于哪一层。
2. 先修正后端口径，再调整前端展示。
3. 复用共享工具，不要平行复制同类能力。
4. 不要再为单个功能单独开"特权目录"。
