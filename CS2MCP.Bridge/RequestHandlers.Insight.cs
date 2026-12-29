using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Entities;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Events;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Edge = Game.Net.Edge;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using StorageCompany = Game.Companies.StorageCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using CargoTransport = Game.Vehicles.CargoTransport;

namespace CS2MCP
{
    /// <summary>
    /// City insight and environment tools that the game shows in its panels but the bridge
    /// did not expose yet: companies (CompanySection: income, profit, worth, costs, production),
    /// trade (OutsideConnectionsInfoviewUISystem top imports and exports, plus the cargo vehicles
    /// moving to and from each outside connection), road usage (which vehicles are on, or
    /// will drive over, a road segment, and where they come from and go to), the event journal
    /// (EventJournalSystem), time advance (TimeSystem.DebugAdvanceTime), weather overrides
    /// (ClimateSystem overridable properties), water sources (the editor's water tool entities:
    /// WaterSourceData + Transform) and surface areas (area prefabs with SurfaceData).
    /// </summary>
    public sealed partial class RequestHandlers
    {
        // ------------------------------------------------------------------ shared helpers

        private string DistrictLabel(Entity district)
        {
            if (district == Entity.Null || !EntityManager.Exists(district))
            {
                return "(no district)";
            }
            NameSystem names = World.GetOrCreateSystemManaged<NameSystem>();
            if (names.TryGetCustomName(district, out string custom) && !string.IsNullOrEmpty(custom))
            {
                return custom;
            }
            return $"district {district.Index}:{district.Version}";
        }

        /// <summary>Walks from a target, renter, lane or sub-object to the building or outside connection it belongs to.</summary>
        private Entity ResolvePlace(Entity target)
        {
            if (target == Entity.Null || !EntityManager.Exists(target))
            {
                return Entity.Null;
            }
            if (EntityManager.HasComponent<PropertyRenter>(target))
            {
                target = EntityManager.GetComponentData<PropertyRenter>(target).m_Property;
            }
            for (int i = 0; i < 6 && target != Entity.Null && EntityManager.Exists(target); i++)
            {
                if (EntityManager.HasComponent<Game.Objects.OutsideConnection>(target) || EntityManager.HasComponent<Building>(target))
                {
                    return target;
                }
                if (!EntityManager.HasComponent<Owner>(target))
                {
                    break;
                }
                target = EntityManager.GetComponentData<Owner>(target).m_Owner;
            }
            return target != Entity.Null && EntityManager.Exists(target) ? target : Entity.Null;
        }

        private string PlaceKind(Entity place)
        {
            if (place == Entity.Null) return "none";
            if (EntityManager.HasComponent<Game.Objects.OutsideConnection>(place)) return "outsideCity";
            if (EntityManager.HasComponent<ResidentialProperty>(place)) return "residential";
            if (EntityManager.HasComponent<CommercialProperty>(place)) return "commercial";
            if (EntityManager.HasComponent<OfficeProperty>(place)) return "office";
            if (EntityManager.HasComponent<IndustrialProperty>(place) || EntityManager.HasComponent<ExtractorProperty>(place)
                || EntityManager.HasComponent<StorageProperty>(place))
            {
                return "industrial";
            }
            if (EntityManager.HasComponent<Building>(place)) return "serviceOrOther";
            if (EntityManager.HasComponent<Edge>(place) || EntityManager.HasComponent<Game.Net.Node>(place)) return "street";
            return "other";
        }

        private bool TryPlacePosition(Entity place, out float3 position)
        {
            position = default;
            if (place == Entity.Null) return false;
            if (EntityManager.TryGetComponent(place, out Game.Objects.Transform transform))
            {
                position = transform.m_Position;
                return true;
            }
            if (EntityManager.TryGetComponent(place, out Game.Net.Node node))
            {
                position = node.m_Position;
                return true;
            }
            if (EntityManager.TryGetComponent(place, out Curve curve))
            {
                position = Colossal.Mathematics.MathUtils.Position(curve.m_Bezier, 0.5f);
                return true;
            }
            return false;
        }

        private Entity DistrictOf(Entity place)
        {
            return place != Entity.Null && EntityManager.TryGetComponent(place, out CurrentDistrict cd) ? cd.m_District : Entity.Null;
        }

        private static string ResourceName(Resource r)
        {
            return r == Resource.NoResource ? null : r.ToString();
        }

        // ------------------------------------------------------------------ companies

        /// <summary>
        /// GET /city/companies[?kind=commercial|industrial|office|extractor|storage][&amp;resource=Food]
        /// [&amp;x=&amp;z=&amp;radius=][&amp;losing=true][&amp;sort=profit|-profit|workers|worth][&amp;limit=30]:
        /// every company with the numbers of the game's company panel (CompanySection.QueryCompanyData:
        /// income, profit, worth, wages, rent, utilities, tax, resource purchases, customers) plus
        /// workers, inputs and output, and a summary per kind and output resource.
        /// </summary>
        private BridgeResponse GetCompanies(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            request.Query.TryGetValue("kind", out string kindFilter);
            request.Query.TryGetValue("resource", out string resourceFilter);
            bool losingOnly = request.Query.TryGetValue("losing", out string losingRaw) && (losingRaw == "true" || losingRaw == "1");
            bool hasCenter = request.TryGetFloat("x", out float cx) & request.TryGetFloat("z", out float cz);
            float radius = request.TryGetFloat("radius", out float r0) ? math.max(r0, 1f) : 500f;
            int limit = request.TryGetInt("limit", out int l0) ? math.clamp(l0, 1, 300) : 30;
            request.Query.TryGetValue("sort", out string sort);

            EntityQuery query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using NativeArray<Entity> companies = query.ToEntityArray(Allocator.Temp);
            query.Dispose();

            var rows = new List<Dictionary<string, object>>();
            var summary = new Dictionary<string, (int count, int losing, long profit, int workers, int maxWorkers)>();
            int total = 0;
            foreach (Entity company in companies)
            {
                string kind = EntityManager.HasComponent<ExtractorCompany>(company) ? "extractor"
                    : EntityManager.HasComponent<StorageCompany>(company) ? "storage"
                    : EntityManager.HasComponent<ServiceAvailable>(company) ? "commercial"
                    : EntityManager.HasComponent<OfficeCompany>(company) ? "office"
                    : EntityManager.HasComponent<ProcessingCompany>(company) ? "industrial"
                    : "other";
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(company).m_Prefab;
                Resource in1 = Resource.NoResource, in2 = Resource.NoResource, output = Resource.NoResource;
                if (EntityManager.TryGetComponent(prefab, out IndustrialProcessData process))
                {
                    in1 = process.m_Input1.m_Resource;
                    in2 = process.m_Input2.m_Resource;
                    output = process.m_Output.m_Resource;
                }
                if (kind == "office" && output == Resource.NoResource) { }
                Entity building = EntityManager.GetComponentData<PropertyRenter>(company).m_Property;
                TryPlacePosition(building, out float3 pos);
                CompanyStatisticData stats = EntityManager.TryGetComponent(company, out CompanyStatisticData s) ? s : default;
                int workers = EntityManager.TryGetBuffer(company, true, out DynamicBuffer<Employee> employees) ? employees.Length : 0;
                int maxWorkers = EntityManager.TryGetComponent(company, out WorkProvider wp) ? wp.m_MaxWorkers : 0;

                string summaryKey = kind + ":" + (ResourceName(output) ?? "-");
                summary.TryGetValue(summaryKey, out var agg);
                agg.count++;
                if (stats.m_Profit < 0) agg.losing++;
                agg.profit += stats.m_Profit;
                agg.workers += workers;
                agg.maxWorkers += maxWorkers;
                summary[summaryKey] = agg;

                if (!string.IsNullOrEmpty(kindFilter) && !string.Equals(kindFilter, kind, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(resourceFilter)
                    && !string.Equals(resourceFilter, ResourceName(output), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(resourceFilter, ResourceName(in1), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(resourceFilter, ResourceName(in2), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (losingOnly && stats.m_Profit >= 0) continue;
                if (hasCenter && math.distance(pos.xz, new float2(cx, cz)) > radius) continue;
                total++;

                float efficiency = 1f;
                if (EntityManager.TryGetBuffer(building, true, out DynamicBuffer<Efficiency> eff))
                {
                    for (int k = 0; k < eff.Length; k++) efficiency *= math.max(0f, eff[k].m_Efficiency);
                }
                rows.Add(new Dictionary<string, object>
                {
                    ["company"] = EntityRefOf(company),
                    ["prefab"] = PrefabNameOfEntity(company),
                    ["kind"] = kind,
                    ["building"] = EntityRefOf(building),
                    ["buildingPrefab"] = PrefabNameOfEntity(building),
                    ["x"] = math.round(pos.x),
                    ["z"] = math.round(pos.z),
                    ["district"] = DistrictLabel(DistrictOf(building)),
                    ["input1"] = ResourceName(in1),
                    ["input2"] = ResourceName(in2),
                    ["output"] = ResourceName(output),
                    ["workers"] = workers,
                    ["maxWorkers"] = maxWorkers,
                    ["buildingEfficiency"] = math.round(efficiency * 100f) / 100f,
                    ["profitability"] = EntityManager.TryGetComponent(company, out Profitability p) ? p.m_Profitability : (int?)null,
                    ["income"] = stats.m_Income,
                    ["profit"] = stats.m_Profit,
                    ["worth"] = stats.m_Worth,
                    ["wagePaid"] = stats.m_WagePaid,
                    ["rentPaid"] = stats.m_RentPaid,
                    ["utilitiesPaid"] = stats.m_ElectricityPaid + stats.m_WaterPaid + stats.m_SewagePaid + stats.m_GarbagePaid,
                    ["taxPaid"] = stats.m_TaxPaid,
                    ["resourcePurchases"] = stats.m_CostBuyResource,
                    ["monthlyCustomers"] = stats.m_MonthlyCustomerCount,
                });
            }

            IEnumerable<Dictionary<string, object>> ordered;
            switch (sort)
            {
                case "-profit": ordered = rows.OrderByDescending(r => (int)r["profit"]); break;
                case "workers": ordered = rows.OrderByDescending(r => (int)r["workers"]); break;
                case "worth": ordered = rows.OrderBy(r => (int)r["worth"]); break;
                default: ordered = rows.OrderBy(r => (int)r["profit"]); break;
            }
            return BridgeResponse.Json(new
            {
                companiesInCity = companies.Length,
                matching = total,
                returned = math.min(total, limit),
                companies = ordered.Take(limit).ToList(),
                summaryByKindAndOutput = summary.OrderByDescending(kv => kv.Value.count).Select(kv => new
                {
                    group = kv.Key,
                    kv.Value.count,
                    kv.Value.losing,
                    averageProfit = kv.Value.count > 0 ? kv.Value.profit / kv.Value.count : 0,
                    kv.Value.workers,
                    kv.Value.maxWorkers,
                }).ToList(),
                note = "numbers as in the game's company panel (CompanyStatisticData): income, profit and costs are the company's " +
                       "running totals the economy updates; profit < 0 means it is losing money and may move out. " +
                       "Low workers vs maxWorkers = labour shortage; low buildingEfficiency = missing services (garbage, power, water).",
            });
        }

        // ------------------------------------------------------------------ trade

        /// <summary>
        /// GET /city/trade: top imports and exports per resource, computed like the game's outside
        /// connections info view (production vs industrial and commercial consumption), and per outside
        /// connection the delivery and cargo vehicles now heading to it (leaving the city) or coming
        /// from it, with resources and amounts.
        /// </summary>
        private BridgeResponse GetTrade(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            NativeArray<int> production = World.GetOrCreateSystemManaged<CountCompanyDataSystem>().GetProduction(out JobHandle d1);
            NativeArray<int> industrial = World.GetOrCreateSystemManaged<IndustrialDemandSystem>().GetConsumption(out JobHandle d2);
            NativeArray<int> commercial = World.GetOrCreateSystemManaged<CommercialDemandSystem>().GetConsumption(out JobHandle d3);
            JobHandle.CompleteAll(ref d1, ref d2, ref d3);
            var imports = new List<(string name, int amount)>();
            var exports = new List<(string name, int amount)>();
            foreach (Resource r in Enum.GetValues(typeof(Resource)))
            {
                if (r == Resource.NoResource || r == Resource.Last || r == Resource.Money || r == Resource.All) continue;
                int idx = EconomyUtils.GetResourceIndex(r);
                if (idx < 0 || idx >= production.Length || idx >= industrial.Length || idx >= commercial.Length) continue;
                int prod = production[idx], ind = industrial[idx], com = commercial[idx];
                int localUse = math.min(ind + com, prod);
                int indLocal = math.min(ind, localUse);
                int indShort = ind - indLocal;
                int comLocal = math.min(com, localUse - indLocal);
                int import = com - comLocal + indShort;
                int export = prod - localUse;
                if (import > 0) imports.Add((r.ToString(), import));
                if (export > 0) exports.Add((r.ToString(), export));
            }

            // Outside connections and the cargo vehicles moving to or from them.
            EntityQuery ocQuery = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using NativeArray<Entity> connections = ocQuery.ToEntityArray(Allocator.Temp);
            ocQuery.Dispose();
            var perConnection = new Dictionary<Entity, Dictionary<string, int>>();
            foreach (Entity oc in connections) perConnection[oc] = new Dictionary<string, int>();

            void Count(Entity oc, string key, int amount)
            {
                if (!perConnection.TryGetValue(oc, out var d)) return;
                d.TryGetValue(key, out int v);
                d[key] = v + amount;
            }

            EntityQuery vQuery = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<CargoTransport>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using NativeArray<Entity> vehicles = vQuery.ToEntityArray(Allocator.Temp);
            vQuery.Dispose();
            int toOutside = 0, fromOutside = 0;
            foreach (Entity v in vehicles)
            {
                Entity target = EntityManager.TryGetComponent(v, out Target t) ? ResolvePlace(t.m_Target) : Entity.Null;
                Entity owner = EntityManager.TryGetComponent(v, out Owner o) ? ResolvePlace(o.m_Owner) : Entity.Null;
                string what = "cargo";
                int amount = 1;
                if (EntityManager.TryGetComponent(v, out DeliveryTruck truck))
                {
                    what = truck.m_Resource == Resource.NoResource ? "empty" : truck.m_Resource.ToString();
                    amount = math.max(truck.m_Amount, 0);
                }
                else if (EntityManager.HasComponent<Game.Vehicles.Train>(v)) what = "cargoTrain";
                else if (EntityManager.HasComponent<Game.Vehicles.Watercraft>(v)) what = "cargoShip";
                else if (EntityManager.HasComponent<Game.Vehicles.Aircraft>(v)) what = "cargoPlane";
                if (target != Entity.Null && perConnection.ContainsKey(target))
                {
                    toOutside++;
                    Count(target, "vehiclesHeadingOut", 1);
                    Count(target, "out:" + what, amount);
                }
                if (owner != Entity.Null && perConnection.ContainsKey(owner))
                {
                    fromOutside++;
                    Count(owner, "vehiclesFromHere", 1);
                    Count(owner, "in:" + what, amount);
                }
            }

            var connectionRows = new List<object>();
            foreach (Entity oc in connections)
            {
                TryPlacePosition(oc, out float3 pos);
                var d = perConnection[oc];
                connectionRows.Add(new
                {
                    connection = EntityRefOf(oc),
                    prefab = PrefabNameOfEntity(oc),
                    x = math.round(pos.x),
                    z = math.round(pos.z),
                    traffic = d.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                });
            }
            return BridgeResponse.Json(new
            {
                topImports = imports.OrderByDescending(i => i.amount).Take(15).Select(i => new { resource = i.name, amount = i.amount }).ToList(),
                topExports = exports.OrderByDescending(e => e.amount).Take(15).Select(e => new { resource = e.name, amount = e.amount }).ToList(),
                cargoVehiclesHeadingOut = toOutside,
                cargoVehiclesFromOutside = fromOutside,
                connections = connectionRows,
                note = "topImports/topExports use the formula of the game's outside connections info view (production minus " +
                       "industrial then commercial consumption). Per connection: 'out:X' = amount of X on vehicles now heading " +
                       "to it (export or leaving), 'in:X' = amount on vehicles that came from it (import). A snapshot of vehicles " +
                       "on the move, not a monthly total.",
            });
        }

        // ------------------------------------------------------------------ road usage

        /// <summary>
        /// GET /road/usage?index=&amp;version=[&amp;limit=10][&amp;cell=250]: which road vehicles are on the segment now or
        /// have it on their remaining path (current lane, navigation lanes and path elements), grouped by
        /// direction, vehicle kind, origin and destination (district, kind, top buildings and map cells).
        /// Like the game's route highlight for a selected road, for finding where the traffic on a jammed
        /// segment wants to go and which alternative route would serve it.
        /// </summary>
        private BridgeResponse GetRoadUsage(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveEntityParam(request, "road", out Entity edge, out error))
            {
                return error;
            }
            if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.TryGetBuffer(edge, true, out DynamicBuffer<Game.Net.SubLane> subLanes))
            {
                return BridgeResponse.Error(400, "entity is not a road segment with lanes");
            }
            int limit = request.TryGetInt("limit", out int l0) ? math.clamp(l0, 1, 50) : 10;
            float cell = request.TryGetFloat("cell", out float c0) ? math.max(c0, 50f) : 250f;

            var lanes = new Dictionary<Entity, bool>(); // lane -> forward (start node to end node)
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity lane = subLanes[i].m_SubLane;
                bool forward = !EntityManager.TryGetComponent(lane, out EdgeLane el) || el.m_EdgeDelta.y >= el.m_EdgeDelta.x;
                lanes[lane] = forward;
            }
            Edge e = EntityManager.GetComponentData<Edge>(edge);
            TryPlacePosition(e.m_Start, out float3 startPos);
            TryPlacePosition(e.m_End, out float3 endPos);

            var byDirection = new Dictionary<string, int>();
            var byKind = new Dictionary<string, int>();
            var destDistrict = new Dictionary<string, int>();
            var origDistrict = new Dictionary<string, int>();
            var destKind = new Dictionary<string, int>();
            var origKind = new Dictionary<string, int>();
            var destBuilding = new Dictionary<Entity, int>();
            var origBuilding = new Dictionary<Entity, int>();
            var destCell = new Dictionary<string, int>();
            var origCell = new Dictionary<string, int>();
            int onNow = 0, ahead = 0, scanned = 0;

            void Inc<T>(Dictionary<T, int> d, T k) { d.TryGetValue(k, out int v); d[k] = v + 1; }
            string CellOf(float3 p) => $"{math.round(p.x / cell) * cell},{math.round(p.z / cell) * cell}";

            using NativeArray<Entity> cars = DrivingCarQuery.ToEntityArray(Allocator.Temp);
            foreach (Entity car in cars)
            {
                scanned++;
                bool? forward = null;
                bool now = false;
                Entity current = EntityManager.GetComponentData<CarCurrentLane>(car).m_Lane;
                if (lanes.TryGetValue(current, out bool f0)) { forward = f0; now = true; }
                if (forward == null && EntityManager.TryGetBuffer(car, true, out DynamicBuffer<CarNavigationLane> nav))
                {
                    for (int i = 0; i < nav.Length && forward == null; i++)
                    {
                        if (lanes.TryGetValue(nav[i].m_Lane, out bool f1)) forward = f1;
                    }
                }
                if (forward == null && EntityManager.TryGetBuffer(car, true, out DynamicBuffer<PathElement> path))
                {
                    int start = EntityManager.TryGetComponent(car, out PathOwner po) ? math.max(po.m_ElementIndex, 0) : 0;
                    for (int i = start; i < path.Length && forward == null; i++)
                    {
                        if (lanes.TryGetValue(path[i].m_Target, out bool f2)) forward = f2;
                    }
                }
                if (forward == null) continue;
                if (now) onNow++; else ahead++;
                Inc(byDirection, forward.Value ? "startToEnd" : "endToStart");
                Inc(byKind, VehicleKind(car));

                Entity dest = EntityManager.TryGetComponent(car, out Target t) ? ResolvePlace(t.m_Target) : Entity.Null;
                Entity origin = Entity.Null;
                if (EntityManager.TryGetComponent(car, out Owner owner))
                {
                    Entity o = owner.m_Owner;
                    // Personal cars belong to a household: its home is the origin side of the trip pair.
                    origin = ResolvePlace(o);
                    if (origin == Entity.Null && EntityManager.HasComponent<TouristHousehold>(o)) origin = Entity.Null;
                }
                Inc(destKind, PlaceKind(dest));
                Inc(origKind, PlaceKind(origin));
                Inc(destDistrict, PlaceKind(dest) == "outsideCity" ? "(outside city)" : DistrictLabel(DistrictOf(dest)));
                Inc(origDistrict, PlaceKind(origin) == "outsideCity" ? "(outside city)" : DistrictLabel(DistrictOf(origin)));
                if (dest != Entity.Null) Inc(destBuilding, dest);
                if (origin != Entity.Null) Inc(origBuilding, origin);
                if (TryPlacePosition(dest, out float3 dp)) Inc(destCell, CellOf(dp));
                if (TryPlacePosition(origin, out float3 op)) Inc(origCell, CellOf(op));
            }

            object Top<T>(Dictionary<T, int> d) => d.OrderByDescending(kv => kv.Value).Take(limit)
                .Select(kv => new { key = kv.Key.ToString(), vehicles = kv.Value }).ToList();
            object TopPlaces(Dictionary<Entity, int> d) => d.OrderByDescending(kv => kv.Value).Take(limit).Select(kv =>
            {
                TryPlacePosition(kv.Key, out float3 p);
                return new { place = EntityRefOf(kv.Key), prefab = PrefabNameOfEntity(kv.Key), kind = PlaceKind(kv.Key), x = math.round(p.x), z = math.round(p.z), vehicles = kv.Value };
            }).ToList();

            return BridgeResponse.Json(new
            {
                road = EntityRefOf(edge),
                prefab = PrefabNameOfEntity(edge),
                start = new { x = math.round(startPos.x), z = math.round(startPos.z) },
                end = new { x = math.round(endPos.x), z = math.round(endPos.z) },
                vehiclesScanned = scanned,
                vehiclesOnSegmentNow = onNow,
                vehiclesWithSegmentAhead = ahead,
                byDirection,
                byVehicleKind = Top(byKind),
                destinationKinds = Top(destKind),
                destinationDistricts = Top(destDistrict),
                destinationCells = Top(destCell),
                topDestinations = TopPlaces(destBuilding),
                originKinds = Top(origKind),
                originDistricts = Top(origDistrict),
                originCells = Top(origCell),
                topOrigins = TopPlaces(origBuilding),
                note = "origin = the vehicle's owner (household home for personal cars, company or service building for trucks " +
                       "and service vehicles, outside connection for visitors and imports); for a car driving home origin and " +
                       "destination are the same place. Cells are map squares of 'cell' metres (centre x,z). Use the busiest " +
                       "origin/destination pairs to decide where a bypass, new link or transit line takes this traffic off the road.",
            });
        }

        // ------------------------------------------------------------------ event journal

        /// <summary>GET /city/journal[?limit=20]: the game's event journal (EventJournalSystem) with event data and city effects.</summary>
        private BridgeResponse GetJournal(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            int limit = request.TryGetInt("limit", out int l0) ? math.clamp(l0, 1, 200) : 20;
            EventJournalSystem journal = World.GetOrCreateSystemManaged<EventJournalSystem>();
            uint frame = World.GetOrCreateSystemManaged<SimulationSystem>().frameIndex;
            var rows = new List<object>();
            NativeList<Entity> list = journal.eventJournal;
            int count = list.IsCreated ? list.Length : 0;
            for (int i = count - 1; i >= 0 && rows.Count < limit; i--)
            {
                Entity entry = list[i];
                if (!EntityManager.Exists(entry)) continue;
                EventJournalEntry data = EntityManager.TryGetComponent(entry, out EventJournalEntry ed) ? ed : default;
                var values = new Dictionary<string, int>();
                if (EntityManager.TryGetBuffer(entry, true, out DynamicBuffer<EventJournalData> buf))
                {
                    for (int k = 0; k < buf.Length; k++) values[buf[k].m_Type.ToString()] = buf[k].m_Value;
                }
                var effects = new List<object>();
                if (EntityManager.TryGetBuffer(entry, true, out DynamicBuffer<EventJournalCityEffect> eff))
                {
                    for (int k = 0; k < eff.Length; k++)
                    {
                        effects.Add(new { type = eff[k].m_Type.ToString(), start = eff[k].m_StartValue, now = eff[k].m_Value, change = eff[k].m_Value - eff[k].m_StartValue });
                    }
                }
                Entity ev = data.m_Event;
                string prefab = ev != Entity.Null && EntityManager.Exists(ev) ? PrefabNameOfEntity(ev) : PrefabNameOfEntity(entry);
                rows.Add(new
                {
                    entry = EntityRefOf(entry),
                    eventPrefab = prefab,
                    daysAgo = data.m_StartFrame > 0 && frame >= data.m_StartFrame ? math.round((frame - data.m_StartFrame) / (float)FramesPerDay * 10f) / 10f : (float?)null,
                    state = EntityManager.HasComponent<EventJournalCompleted>(entry) ? "completed"
                        : EntityManager.HasComponent<EventJournalPending>(entry) ? "pending" : "running",
                    data = values,
                    cityEffects = effects,
                });
            }
            return BridgeResponse.Json(new { entries = count, returned = rows.Count, journal = rows,
                note = "newest first; cityEffects compare a city value at the event's start with now" });
        }

        // ------------------------------------------------------------------ time and weather

        /// <summary>POST /sim/time?advanceMinutes=N: moves the clock forward (TimeSystem.DebugAdvanceTime), e.g. to skip the night.</summary>
        private BridgeResponse AdvanceTime(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!request.TryGetInt("advanceMinutes", out int minutes) || minutes < 1 || minutes > 10080)
            {
                return BridgeResponse.Error(400, "advanceMinutes must be 1..10080 (a week)");
            }
            TimeSystem time = World.GetOrCreateSystemManaged<TimeSystem>();
            string before = SafeGameDateTime(time);
            time.DebugAdvanceTime(minutes);
            return BridgeResponse.Json(new
            {
                before,
                advancedMinutes = minutes,
                note = "the clock jumped (the new time shows after the next simulation tick, so unpause briefly); citizens switch to the new time's schedule over the next minutes, so wait " +
                       "about an in-game hour before measuring traffic. The jump does not run the simulation (no income or growth).",
            });
        }

        /// <summary>GET /city/weather: current weather values and overrides (ClimateSystem).</summary>
        private BridgeResponse GetWeather(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            ClimateSystem climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            object Prop(Game.OverridableProperty<float> p) => new { value = math.round(p.value * 100f) / 100f, overridden = p.overrideState, overrideValue = p.overrideValue };
            return BridgeResponse.Json(new
            {
                classification = climate.classification.ToString(),
                temperature = Prop(climate.temperature),
                precipitation = Prop(climate.precipitation),
                cloudiness = Prop(climate.cloudiness),
                fog = Prop(climate.fog),
                aurora = Prop(climate.aurora),
                averageTemperature = climate.averageTemperature,
                freezingTemperature = climate.freezingTemperature,
                note = "set with POST /city/weather/set?precipitation=0..1&cloudiness=0..1&fog=0..1&temperature=C, clear=true removes all overrides",
            });
        }

        /// <summary>POST /city/weather/set?precipitation=&amp;cloudiness=&amp;fog=&amp;aurora=&amp;temperature=[&amp;clear=true]: weather overrides.</summary>
        private BridgeResponse SetWeather(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            ClimateSystem climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            var changed = new List<string>();
            if (request.Query.TryGetValue("clear", out string clear) && (clear == "true" || clear == "1"))
            {
                climate.temperature.overrideState = false;
                climate.precipitation.overrideState = false;
                climate.cloudiness.overrideState = false;
                climate.fog.overrideState = false;
                climate.aurora.overrideState = false;
                changed.Add("all overrides cleared");
            }
            void Apply(string key, Game.OverridableProperty<float> prop, float min, float max)
            {
                if (request.TryGetFloat(key, out float v))
                {
                    prop.overrideValue = math.clamp(v, min, max);
                    prop.overrideState = true;
                    changed.Add(key);
                }
            }
            Apply("precipitation", climate.precipitation, 0f, 1f);
            Apply("cloudiness", climate.cloudiness, 0f, 1f);
            Apply("fog", climate.fog, 0f, 1f);
            Apply("aurora", climate.aurora, 0f, 1f);
            Apply("temperature", climate.temperature, -50f, 60f);
            if (changed.Count == 0)
            {
                return BridgeResponse.Error(400, "give precipitation, cloudiness, fog, aurora (0..1), temperature (C) or clear=true");
            }
            return BridgeResponse.Json(new { changed, note = "overrides stay until cleared; snow needs temperature below freezing and precipitation > 0" });
        }

        // ------------------------------------------------------------------ water sources

        private static readonly string[] WaterSourceKinds = { "rate", "level", "river", "sea" };

        /// <summary>GET /water/sources[?x=&amp;z=&amp;radius=]: the map's water sources (WaterSourceData + Transform).</summary>
        private BridgeResponse GetWaterSources(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            bool hasCenter = request.TryGetFloat("x", out float cx) & request.TryGetFloat("z", out float cz);
            float radius = request.TryGetFloat("radius", out float r0) ? r0 : 1000f;
            EntityQuery q = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Simulation.WaterSourceData>(), ComponentType.ReadOnly<Game.Objects.Transform>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using NativeArray<Entity> sources = q.ToEntityArray(Allocator.Temp);
            q.Dispose();
            var rows = new List<object>();
            foreach (Entity s in sources)
            {
                var d = EntityManager.GetComponentData<Game.Simulation.WaterSourceData>(s);
                float3 p = EntityManager.GetComponentData<Game.Objects.Transform>(s).m_Position;
                if (hasCenter && math.distance(p.xz, new float2(cx, cz)) > radius) continue;
                rows.Add(new
                {
                    source = EntityRefOf(s),
                    kind = d.m_ConstantDepth >= 0 && d.m_ConstantDepth < WaterSourceKinds.Length ? WaterSourceKinds[d.m_ConstantDepth] : d.m_ConstantDepth.ToString(),
                    x = math.round(p.x),
                    z = math.round(p.z),
                    radius = d.m_Radius,
                    height = d.m_Height,
                    polluted = d.m_Polluted,
                });
            }
            return BridgeResponse.Json(new { count = rows.Count, sources = rows,
                note = "kind rate: height = water amount added per tick (spring); level/river/sea: height = water surface level (absolute metres)" });
        }

        /// <summary>
        /// POST /build/water-source?x=&amp;z=[&amp;kind=rate|level|river|sea][&amp;radius=30][&amp;height=][&amp;polluted=0]: adds a water
        /// source like the editor's water tool. For level, river and sea the height is the absolute water level
        /// (default: terrain + 5 m); for rate it is the amount of water added (default 10).
        /// POST /build/water-source/edit?source=i:v&amp;... changes one; /build/water-source/remove?source=i:v deletes one.
        /// </summary>
        private BridgeResponse BuildWaterSource(BridgeRequest request, string mode)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            Entity target = Entity.Null;
            if (mode != "add")
            {
                if (!TryResolveEntityParam(request, "source", out target, out error)) return error;
                if (!EntityManager.HasComponent<Game.Simulation.WaterSourceData>(target)) return BridgeResponse.Error(400, "entity is not a water source");
                if (mode == "remove")
                {
                    EntityManager.AddComponent<Deleted>(target);
                    return BridgeResponse.Json(new { removed = EntityRefOf(target), note = "the water already on the map drains or evaporates over time" });
                }
            }
            Game.Simulation.WaterSourceData data = target != Entity.Null
                ? EntityManager.GetComponentData<Game.Simulation.WaterSourceData>(target)
                : new Game.Simulation.WaterSourceData { m_Radius = 30f, m_Height = 10f, m_Modifier = 1f, m_Id = -1 };
            float3 position = target != Entity.Null ? EntityManager.GetComponentData<Game.Objects.Transform>(target).m_Position : default;
            bool hasX = request.TryGetFloat("x", out float x), hasZ = request.TryGetFloat("z", out float z);
            if (mode == "add" && !(hasX && hasZ)) return BridgeResponse.Error(400, "x and z are required");
            if (hasX) position.x = x;
            if (hasZ) position.z = z;
            TerrainSystem terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            TerrainHeightData heights = terrain.GetHeightData();
            float ground = TerrainUtils.SampleHeight(ref heights, position);
            position.y = ground;
            if (request.Query.TryGetValue("kind", out string kind) && !string.IsNullOrEmpty(kind))
            {
                int k = Array.IndexOf(WaterSourceKinds, kind.ToLowerInvariant());
                if (k < 0) return BridgeResponse.Error(400, "kind must be rate, level, river or sea");
                data.m_ConstantDepth = k;
                if (!request.Query.ContainsKey("height")) data.m_Height = k == 0 ? 10f : ground + 5f;
            }
            else if (mode == "add" && !request.Query.ContainsKey("height"))
            {
                data.m_Height = 10f;
            }
            if (request.TryGetFloat("radius", out float radius)) data.m_Radius = math.clamp(radius, 1f, 20000f);
            if (request.TryGetFloat("height", out float height)) data.m_Height = data.m_ConstantDepth == 0 ? math.clamp(height, 0f, 1000f) : height;
            if (request.TryGetFloat("polluted", out float polluted)) data.m_Polluted = math.clamp(polluted, 0f, 1f);
            if (data.m_ConstantDepth > 0 && data.m_Height < ground - 50f)
            {
                return BridgeResponse.Error(400, $"water level {data.m_Height:F0} is far below the ground ({ground:F0}); level/river/sea heights are absolute");
            }

            Entity entity = target;
            if (entity == Entity.Null)
            {
                entity = EntityManager.CreateEntity(typeof(Game.Simulation.WaterSourceData), typeof(Game.Objects.Transform), typeof(Created), typeof(Updated));
            }
            else
            {
                EntityManager.AddComponent<Updated>(entity);
            }
            EntityManager.SetComponentData(entity, data);
            EntityManager.SetComponentData(entity, new Game.Objects.Transform { m_Position = position, m_Rotation = quaternion.identity });
            return BridgeResponse.Json(new
            {
                source = EntityRefOf(entity),
                mode,
                kind = WaterSourceKinds[math.clamp(data.m_ConstantDepth, 0, 3)],
                x = math.round(position.x),
                z = math.round(position.z),
                ground = math.round(ground * 10f) / 10f,
                radius = data.m_Radius,
                height = data.m_Height,
                polluted = data.m_Polluted,
                note = "water spreads over the next minutes of simulation; watch it with /screenshot and remove the source if it floods homes. " +
                       "A rate source keeps adding water, so pair it with a way out (river bed or the map edge).",
            });
        }

        // ------------------------------------------------------------------ surfaces

        private EntityQuery m_SurfacePrefabQuery;
        private bool m_SurfacePrefabQueryCreated;

        private EntityQuery SurfacePrefabQuery
        {
            get
            {
                if (!m_SurfacePrefabQueryCreated)
                {
                    m_SurfacePrefabQuery = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<SurfaceData>());
                    m_SurfacePrefabQueryCreated = true;
                }
                return m_SurfacePrefabQuery;
            }
        }

        /// <summary>
        /// POST /build/surface?prefab=&amp;nodes=x1,z1;x2,z2;x3,z3;...: paints a surface area (paving, grass, gravel...)
        /// through the game's area tool pipeline, like /build/district. Without a valid prefab it lists the
        /// surface prefabs.
        /// </summary>
        private BridgeResponse BuildSurface(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            if (!request.Query.TryGetValue("prefab", out string prefabName) || string.IsNullOrEmpty(prefabName)
                || !TryFindPrefabByName(SurfacePrefabQuery, prefabName, out Entity prefabEntity, out PrefabBase prefab))
            {
                using NativeArray<Entity> all = SurfacePrefabQuery.ToEntityArray(Allocator.Temp);
                var names = new List<string>();
                foreach (Entity p in all)
                {
                    PrefabBase pb = prefabSystem.GetPrefab<PrefabBase>(p);
                    if (pb != null) names.Add(pb.name);
                }
                names.Sort();
                return BridgeResponse.Error(400, "give prefab= one of the surface prefabs: " + string.Join(", ", names));
            }
            if (!request.Query.TryGetValue("nodes", out string nodesRaw) || string.IsNullOrEmpty(nodesRaw))
            {
                return BridgeResponse.Error(400, "provide ?nodes=x1,z1;x2,z2;x3,z3;... (3-32 polygon corners, counter-clockwise)");
            }
            string[] pairs = nodesRaw.Split(';');
            if (pairs.Length < 3 || pairs.Length > 32)
            {
                return BridgeResponse.Error(400, "polygon needs 3 to 32 corners");
            }
            TerrainHeightData heightData = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            var nodes = new float3[pairs.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                string[] parts = pairs[i].Split(',');
                if (parts.Length != 2
                    || !float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
                    || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
                {
                    return BridgeResponse.Error(400, $"cannot parse corner '{pairs[i]}'; expected x,z");
                }
                var position = new float3(x, 0f, z);
                position.y = TerrainUtils.SampleHeight(ref heightData, position);
                nodes[i] = position;
            }
            BridgeToolSystem tool = World.GetOrCreateSystemManaged<BridgeToolSystem>();
            if (!tool.TryQueueArea(prefabEntity, prefab, nodes, request))
            {
                return BridgeResponse.Error(409, "another build operation is in progress, retry shortly");
            }
            return null;
        }
    }
}
