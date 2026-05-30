using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Game.Pathfind;
using Unity.Entities;

namespace Transit_Scope.code
{
    // 交通可视化分类枚举：9 类最终展示类型，替代原版 6 类并对 Car 做进一步细分
    internal enum RouteVisualizationKind
    {
        CargoFreight = 0,     // 货运
        PrivateCar = 1,       // 私家车
        PublicTransport = 2,  // 公共交通
        PublicService = 3,    // 公共服务
        Watercraft = 4,       // 船只
        Aircraft = 5,         // 飞机
        Train = 6,            // 火车
        Human = 7,            // 行人
        Bicycle = 8           // 自行车
    }

    // 路线可视化类型工具类：提供固定输出顺序，保证前后端一致
    internal static class RouteVisualizationKinds
    {
        // 9 类固定排序数组，后端聚合和前端展示均按此顺序输出
        public static readonly RouteVisualizationKind[] Ordered =
        {
            RouteVisualizationKind.CargoFreight,
            RouteVisualizationKind.PrivateCar,
            RouteVisualizationKind.PublicTransport,
            RouteVisualizationKind.PublicService,
            RouteVisualizationKind.Watercraft,
            RouteVisualizationKind.Aircraft,
            RouteVisualizationKind.Train,
            RouteVisualizationKind.Human,
            RouteVisualizationKind.Bicycle
        };
    }

    // 统计刷新输入上下文：包含选中实体、选择类型及可选的聚合索引
    internal sealed class RouteStatisticsSelectionContext
    {
        public Entity SelectedEntity { get; set; }
        public SelectionToolSystem.SelectionKind SelectedKind { get; set; }
        public int? SelectedIndex { get; set; }
    }

    // 扩展目标集：包含选中实体及其展开的所有子实体，用于路径源匹配
    internal sealed class RouteStatisticsTargetSet
    {
        // 目标实体集合（HashSet 保证去重）
        public HashSet<Entity> Targets { get; } = new();

        public int Count => Targets.Count;

        // 添加非空实体到目标集
        public void Add(Entity entity)
        {
            if (entity != Entity.Null)
            {
                Targets.Add(entity);
            }
        }
    }

    // 单个匹配路径源记录：包含聚合所需的所有数据
    internal sealed class MatchedPathSourceRecord
    {
        public Entity SourceEntity { get; set; }         // 源实体
        public Entity ControllerEntity { get; set; }     // 控制器实体
        public Entity Destination { get; set; }          // 目的地
        public Entity CurrentEdge { get; set; }          // 当前所在道路边
        public PathMethod Methods { get; set; }          // 路径方式
        public RouteVisualizationKind VisualizationKind { get; set; }  // 分类结果
        public List<Entity> RemainingEdges { get; } = new();  // 剩余路径边列表

        // 归一化路线键值：基于目的地和剩余边的哈希，用于桶内合并相同路线
        public ulong NormalizedRouteKey { get; set; }
    }

    // 统计面板中的单行条目（序列化为 JSON 前端的 line item）
    [DataContract]
    internal sealed class RouteStatisticsLineItem
    {
        [DataMember(Name = "routeKey")]
        public string RouteKey { get; set; }         // 路线键值（字符串形式）

        [DataMember(Name = "sourceCount")]
        public int SourceCount { get; set; }         // 该路线包含的源数量

        [DataMember(Name = "sampleEdgeCount")]
        public int SampleEdgeCount { get; set; }     // 样例边数量

        [DataMember(Name = "sampleSource")]
        public int SampleSourceIndex { get; set; }   // 样例源实体索引
    }

    // 统计面板中的一个分类桶（序列化为 JSON）
    [DataContract]
    internal sealed class RouteStatisticsBucket
    {
        [DataMember(Name = "kind")]
        public RouteVisualizationKind Kind { get; set; }  // 可视化分类类型

        [DataMember(Name = "sourceCount")]
        public int SourceCount { get; set; }               // 该桶包含的总源数量

        [DataMember(Name = "truncated")]
        public bool TruncatedBySourceLimit { get; set; }   // 是否因上限截断（当前未使用）

        [DataMember(Name = "lines")]
        public List<RouteStatisticsLineItem> Lines { get; } = new();  // 桶内路线明细列表
    }

    // 后端统计快照：保存一次统计分析的完整结果
    internal sealed class RouteStatisticsSnapshot
    {
        public RouteStatisticsSelectionContext Context { get; set; }       // 输入上下文
        public RouteStatisticsTargetSet TargetSet { get; set; }           // 展开后的目标集
        public List<MatchedPathSourceRecord> MatchedSources { get; } = new();  // 匹配的路径源记录
        public List<RouteStatisticsBucket> Buckets { get; } = new();      // 聚合后的统计桶
    }

    // 前端统计面板 DTO：从快照转换而来，支持 JSON 序列化
    [DataContract]
    internal sealed class RouteStatisticsPanelPayload
    {
        [DataMember(Name = "selectedEntity")]
        public int SelectedEntityIndex { get; set; }     // 选中实体索引

        [DataMember(Name = "selectedKind")]
        public string SelectedKind { get; set; }          // 选中类型

        [DataMember(Name = "targetCount")]
        public int TargetCount { get; set; }              // 目标集大小

        [DataMember(Name = "matchedSourceCount")]
        public int MatchedSourceCount { get; set; }       // 匹配源数量

        [DataMember(Name = "buckets")]
        public List<RouteStatisticsBucket> Buckets { get; } = new();  // 统计桶列表

        // 从快照创建前端 DTO（空安全）
        public static RouteStatisticsPanelPayload FromSnapshot(RouteStatisticsSnapshot snapshot)
        {
            RouteStatisticsPanelPayload payload = new()
            {
                SelectedEntityIndex = snapshot?.Context?.SelectedEntity.Index ?? 0,
                SelectedKind = snapshot?.Context?.SelectedKind.ToString() ?? SelectionToolSystem.SelectionKind.None.ToString(),
                TargetCount = snapshot?.TargetSet?.Count ?? 0,
                MatchedSourceCount = snapshot?.MatchedSources?.Count ?? 0
            };

            if (snapshot != null)
            {
                payload.Buckets.AddRange(snapshot.Buckets);
            }

            return payload;
        }

        // 序列化为 JSON 字符串（使用 DataContractJsonSerializer）
        public string ToJson()
        {
            DataContractJsonSerializer serializer = new(typeof(RouteStatisticsPanelPayload));

            using MemoryStream stream = new();
            serializer.WriteObject(stream, this);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}
