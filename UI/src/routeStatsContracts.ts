export type RouteVisualizationKind =
    | "CargoFreight"
    | "PrivateCar"
    | "PublicTransport"
    | "PublicService"
    | "Watercraft"
    | "Aircraft"
    | "Train"
    | "Human"
    | "Bicycle";

export interface RouteStatisticsBucket {
    kind: RouteVisualizationKind | number;
    sourceCount: number;
    color: string;
}

export interface RouteStatisticsPanelPayload {
    buckets: RouteStatisticsBucket[];
}
