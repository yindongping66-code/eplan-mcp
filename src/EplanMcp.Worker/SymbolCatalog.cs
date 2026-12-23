using System;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 符号语义目录（2026-12-22 实测枚举 GB_symbol/SPECIAL + 官方
    /// Symbol overview 对照）。symbol_search 只按符号名子串匹配、
    /// 无描述，选型靠命名猜正是起保停错选（S 当主触点、SSN 当按钮、
    /// FTR 当热继、Q3 当断路器）的根源。本目录给常用器件的正确
    /// 符号/库/极数/用法与避坑，agent 画图前先查 eplan_symbol_catalog。
    /// verified: measured=真机放置验证；exists=库中实测存在未放置；
    /// inferred=命名/文献推测，用前沙盒验证。
    /// </summary>
    public static class SymbolCatalog
    {
        private sealed class Entry
        {
            public string Key, Name, Library, Symbol, Poles, Usage, Avoid, Verified;
        }

        private static readonly Entry[] Entries =
        {
            new Entry { Key="breaker_3p", Name="断路器三极", Library="GB_symbol", Symbol="FA3", Poles="3",
                Usage="主回路 QF；FA1/2/4 为 1/2/4 极", Avoid="Q3 是三极负荷开关不是断路器", Verified="exists" },
            new Entry { Key="motor_breaker_3p", Name="电动机保护断路器三极", Library="GB_symbol", Symbol="QL3", Poles="3",
                Usage="电机主回路保护开关", Avoid="", Verified="exists" },
            new Entry { Key="contactor_main_no", Name="接触器功率主触点 NO（单极）", Library="GB_symbol", Symbol="SL", Poles="1",
                Usage="KM 主触点：三相用 3×SL 同一设备标识（一个接触器三极）", Avoid="S 是普通辅助触点，不能当主触点；KM2/3/4 是线圈不是触点", Verified="exists" },
            new Entry { Key="contactor_main_nc", Name="接触器功率主触点 NC（单极）", Library="GB_symbol", Symbol="OL", Poles="1",
                Usage="功率 NC 主触点", Avoid="", Verified="exists" },
            new Entry { Key="contactor_main_3p_candidate", Name="三极一体功率触点（候选）", Library="GB_symbol", Symbol="SL3", Poles="3?",
                Usage="库中存在，疑似三极一体；放置前沙盒验证连接点数", Avoid="未验证前不要直接用于正式图", Verified="inferred" },
            new Entry { Key="coil", Name="接触器/继电器线圈", Library="GB_symbol", Symbol="K", Poles="-",
                Usage="KM/KA 线圈；KW 交流继电器，KA* 吸合延时，KR* 释放延时", Avoid="KM2/3/4 后缀不是极数，是多功能线圈编号", Verified="measured" },
            new Entry { Key="aux_no", Name="辅助触点 NO", Library="GB_symbol", Symbol="S", Poles="1",
                Usage="自锁/互锁辅助触点", Avoid="不能当功率主触点（用 SL）", Verified="measured" },
            new Entry { Key="aux_nc", Name="辅助触点 NC", Library="GB_symbol", Symbol="O", Poles="1",
                Usage="热继辅助 NC、互锁 NC；2026-12-23 沙盒放置+PDF目检确认常闭（引脚(0,±4)）", Avoid="OL 是常闭功率主触点（带弧标），互锁辅助不要用 OL", Verified="measured" },
            new Entry { Key="thermal_3p", Name="热继电器三极热元件", Library="GB_symbol", Symbol="FT3", Poles="3",
                Usage="FR 主回路热元件；FT1 单极 FT4 四极", Avoid="FTR1/2/3 是熔断器式隔离开关不是热继", Verified="exists" },
            new Entry { Key="motor_3ph", Name="三相异步电机", Library="GB_symbol", Symbol="M3", Poles="3",
                Usage="M1 电机；M2YD 星三角，M6 变极", Avoid="", Verified="measured" },
            new Entry { Key="motor_star_delta", Name="星三角六端子电机", Library="GB_symbol", Symbol="M2YD", Poles="6",
                Usage="星三角电机 M1：引脚上排 U1/V1/W1 (0/8/16,+8)、下排 U2/V2/W2 (0/8/16,-8)、PE (+24,+8) 右上，2026-12-23 沙盒放置+PDF目检实测；ERDE 按 PE 引脚对齐放其正下方", Avoid="M2YD_1/_3 为横向版引脚朝左右，竖向主回路不要用；M3 只有三端子不能做星三角", Verified="measured" },
            new Entry { Key="timer_coil_on_delay", Name="时间继电器线圈（通电延时）", Library="GB_symbol", Symbol="KA2", Poles="-",
                Usage="KT 线圈：通电/吸合延时，引脚 (0,±4)，触点映像须关；配 SOV/OSV 延时触点同标识 -KT1，2026-12-23 沙盒实测", Avoid="KR2/KT2 不是通电延时线圈（已沙盒排除）", Verified="measured" },
            new Entry { Key="timer_no_delay_close", Name="延时闭合 NO 触点（通电延时）", Library="GB_symbol", Symbol="SOV", Poles="1",
                Usage="KT 延时到闭合：星三角角支路合 KM2；引脚 (0,±4)，默认非主功能，2026-12-23 沙盒实测", Avoid="SSV 是断电延时触点，不要用在通电延时切换", Verified="measured" },
            new Entry { Key="timer_nc_delay_open", Name="延时断开 NC 触点（通电延时）", Library="GB_symbol", Symbol="OSV", Poles="1",
                Usage="KT 延时到断开：星三角星支路断 KM3；引脚 (0,±4)，默认非主功能，2026-12-23 沙盒实测", Avoid="OOV 是断电延时触点，不要用在通电延时切换", Verified="measured" },
            new Entry { Key="pushbutton_no", Name="按钮 NO（启动）", Library="GB_symbol", Symbol="SSD", Poles="1",
                Usage="SB 启动按钮；SSA 通用 NO 按钮；变体0引脚(0,±4)竖向、变体1(±4,0)横向（2026-12-23 沙盒实测）", Avoid="SSN 是凸轮开关不是按钮", Verified="exists" },
            new Entry { Key="pushbutton_nc", Name="按钮 NC（停止）", Library="GB_symbol", Symbol="SOD", Poles="1",
                Usage="SB 停止按钮；SOA 通用 NC 按钮", Avoid="SON 是凸轮开关不是按钮", Verified="exists" },
            new Entry { Key="estop_nc", Name="急停 NC", Library="GB_symbol", Symbol="SONOT1", Poles="1",
                Usage="急停按钮 SONOT1~4", Avoid="", Verified="exists" },
            new Entry { Key="fuse_3p", Name="熔断器三极", Library="GB_symbol", Symbol="F3", Poles="3",
                Usage="F1/F2/Fn 为 1/2/n 极", Avoid="KM 线圈回路不要串保险（用户 2026-12-23 明确）；热继辅助触点 O 不是保险", Verified="exists" },
            new Entry { Key="lamp", Name="指示灯", Library="GB_symbol", Symbol="H", Poles="-",
                Usage="HLED 为 LED 灯；变体0引脚(0,±4)竖向、变体1(±4,0)横向（2026-12-23 沙盒实测，PLC DO 横向支路用变体1）", Avoid="", Verified="measured" },
            new Entry { Key="transformer_1ph", Name="单相变压器", Library="GB_symbol", Symbol="T11", Poles="-",
                Usage="控制变压器；TS11 同类", Avoid="", Verified="exists" },
            new Entry { Key="terminal", Name="端子", Library="GB_symbol", Symbol="X", Poles="1",
                Usage="进线/出线端子排 X1", Avoid="XTRPE 是大框接地端子，电机 PE 接地不要用（观感差、多余引脚）", Verified="exists" },
            new Entry { Key="earth", Name="接地符号", Library="GB_symbol", Symbol="ERDE", Poles="1",
                Usage="电机 PE 接地：变体0 引脚 (0,+2) Up，放电机 PE 引脚正下方相接；电机 PE 引脚向上时用变体2 引脚 (0,-2) Down 放其上方相向（同向不生成连接，2026-12-23 沙盒实测）；标识 -PE 隐藏显示且须设主功能标记（否则 check_run 报设备无主功能）", Avoid="MASSE 是机壳/底盘地（T 形），不是保护接地；XTRPE 大框不要用", Verified="measured" },
            new Entry { Key="potential_def", Name="电位定义点（进电）", Library="SPECIAL", Symbol="PDEF", Poles="1",
                Usage="电位定义点；进电/出点优先用 BP 红色箭头中断点命名", Avoid="GB 的 L1 是电感不是进电；PDEF 实测无引脚（2026-12-23 沙盒）", Verified="exists" },
            new Entry { Key="interruption_point", Name="中断点红色箭头（进电/出线）", Library="SPECIAL", Symbol="BP", Poles="1",
                Usage="进电/出点红色箭头：变体3箭头向下，连接点 (0,-1)Down/(0,0)Up（2026-12-23 沙盒实测）；命名即电位名 L1/L2/L3/U/V/W/L/N，同名自动配对（U/V/W 上下两端同名贯通）、单端开放不报错；经 SymbolReference.Create 派发 InterruptionPoint 并命名，命名后须补 VisibleName+属性放置否则图面不显示名称（回读 Name 带 =+- 前缀、VisibleName 空）；与相邻引脚的连接不进 Pin.Connections，以 GraphicalConnections 线段回读为连通证据", Avoid="普通 Function 创建 BP 报 S063085；TP 是三向连接点不是箭头，PDEF 无引脚；BPIN 单连接点在原点、BPOUT 连接点偏移 4mm，均已实测但模板用 BP", Verified="measured" },
            new Entry { Key="tnode_right", Name="T 节点（向右分支）", Library="SPECIAL", Symbol="TOUR", Poles="-",
                Usage="自锁并联左端分支（200,208)/(200,176) 实测，连接点 Down/Up/Right(+2)", Avoid="TLRU 方向错会断竖线", Verified="measured" },
            new Entry { Key="corner_angle", Name="转角（弯头）", Library="SPECIAL", Symbol="CO", Poles="-",
                Usage="矩形支路右拐角：Routing 2连接点，变体3=Left+Down（右上拐角）、变体2=Left+Up（右下拐角），2026-12-23 完整回路沙盒实测上下支路均连通；无多余引脚、无残桩", Avoid="拐角不要用 T 节点 TOUL/TLRO，第三引脚图面留小竖/斜桩残桩", Verified="measured" },
            new Entry { Key="tnode_left", Name="T 节点（向左分支）", Library="SPECIAL", Symbol="TOUL", Poles="-",
                Usage="T 节点连接点 Down/Up/Left(-2)；仅真三向分支时用", Avoid="当拐角用会留第三引脚残桩，拐角用 CO 转角符号", Verified="measured" },
            new Entry { Key="tnode_up", Name="T 节点（向上分支）", Library="SPECIAL", Symbol="TLRO", Poles="-",
                Usage="TNodeUp 连接点 Up/Left(-2)/Right(+2)，无下桩；星点单轨短接中极用（TOUR 下桩悬空会使整网不生成连接，2026-12-23 沙盒实测）", Avoid="TOUR/TOUL 下端悬空桩作终端不行，BP 箭头作终端也不行", Verified="measured" },
            new Entry { Key="plc_connection", Name="PLC 连接点", Library="GB_symbol", Symbol="PLC_CBOX", Poles="-",
                Usage="分布式 PLC IO 连接点，另有 25 个变体", Avoid="PLC 盒本体需黑盒+连接点拼装；PLC IO 模板用 SPECIAL PLCC+PLCCPP（宏实证）", Verified="exists" },
            new Entry { Key="plc_box", Name="PLC 设备盒", Library="SPECIAL", Symbol="PLCC", Poles="-",
                Usage="PLC 本体盒：ESS/P8 Tutorial PLC_DI_DO 宏中 -K1 即 PLCC 主功能（2026-12-23 宏插入回读+沙盒放置实测）；盒体用 Function.Create(Page,SymbolVariant,PointD,PointD) 设 LogicalArea 包围 PLCCPP 连接点，主功能标识 -A1", Avoid="PLC_CBOX 是 GB 分布式连接点不是盒本体；DC 是变频设备盒不要冒充 PLC", Verified="measured" },
            new Entry { Key="plc_point", Name="PLC 连接点（IO 点）", Library="SPECIAL", Symbol="PLCCPP", Poles="1",
                Usage="PLC IO/电源连接点：变体0引脚(0,+4)Up、变体1(-4,0)Left、变体2(0,-4)Down、变体3(+4,0)Right（2026-12-23 沙盒放置实测；宏中 DI/L+/M 在盒左边缘变体1、DO 在右边缘变体3）；连接点代号写 I0.0/Q0.0/L+/M，同 -A1 标识只 PLCC 盒显示、连接点取消主功能", Avoid="代号不写 check_run 报无代号；左右边缘变体用反引脚朝盒内不连通", Verified="measured" },
            new Entry { Key="sensor_limit_no", Name="限位/接近传感器 NO", Library="GB_symbol", Symbol="SSM", Poles="1",
                Usage="SQ 限位开关 NO：变体0引脚(0,±4)竖向、变体1引脚(±4,0)横向（2026-12-23 沙盒实测，PLC DI 横向支路用变体1）；SSNS1 接近开关同引脚布局", Avoid="SOM 为 NC 限位；传感器供电/三线制接法按实际器件手册，模板为两线触点示意", Verified="measured" },
            new Entry { Key="vfd_box", Name="变频器设备盒", Library="SPECIAL", Symbol="DC", Poles="-",
                Usage="变频器/驱动器本体：DC 设备盒（ESS Frequency_Control 宏中变频器即 DC 盒+DCP 端子），主功能标识 -U1；盒体须用 Function.Create(Page,SymbolVariant,PointD,PointD) 设 LogicalArea 包围端子（两参 Create 只是默认小框、端子不在盒边，fix2 目检；四参重载 2022 DLL 元数据+官方文档查证，fix3/fix4 真机验证通过），端子用 DCP 同标识挂盒边；页上 DC 盒会使后续功能可见名带 >+- 前缀，EnsureDeviceTagDisplay 已清洗",
                Avoid="GBOX33/G33 是三相整流器（3~→直流）不是变频器；PLC_CBOX 是 PLC 盒不要冒充变频器", Verified="measured" },
            new Entry { Key="vfd_terminal", Name="设备盒连接点（变频端子）", Library="SPECIAL", Symbol="DCP", Poles="1",
                Usage="变频器端子 R/S/T/U/V/W/DI1/COM/PE：变体0引脚(0,+3)Up、变体1(-2,0)Left、变体2(0,-4)Down、变体3(+2,0)Right（2026-12-23 沙盒实测）；上端子用变体0引脚朝上、下端子用变体2引脚朝下（引脚朝外，2026-12-23 真机复验纠正：朝内同向不连通且上下直通），控制端子 DI1 落盒右边缘变体3引脚朝右经 CO 转角接 SB2（fix3 真机连通），COM 落盒底边变体2引脚朝下直下接 N（fix4：右边缘转角接中断点会被 validate 误报未连接），连接点代号写端子名，同 -U1 标识只 DC 盒显示",
                Avoid="DCP 是设备连接点不是普通端子 X；代号不写 check_run 报无代号", Verified="measured" },
            new Entry { Key="rectifier_3ph", Name="三相整流器", Library="GB_symbol", Symbol="G33", Poles="3",
                Usage="3~交流→直流整流（GBOX33 同义），引脚上排(0/8/16,+8)下排(0/8/16,-8)，2026-12-23 沙盒放置+PDF目检",
                Avoid="不是变频器（输出直流不是可变频交流），变频模板不要用", Verified="measured" },
            new Entry { Key="breaker_2p", Name="断路器二极", Library="GB_symbol", Symbol="FA2", Poles="2",
                Usage="单相 L/N 进电保护 QF：引脚 (0,±4)/(16,±4)，极距 16（2026-12-23 沙盒放置实测）；FA1 单极引脚 (0,±4) 作 24V 输出保护", Avoid="FA3 三极极距 8，不要混用坐标", Verified="measured" },
            new Entry { Key="breaker_1p", Name="断路器单极", Library="GB_symbol", Symbol="FA1", Poles="1",
                Usage="24V 输出 P24 保护/支路保护：引脚 (0,±4)（2026-12-23 沙盒放置实测；P8 Tutorial Supply_24DC 宏中 FC7/FC8/FC9 均为 FA1）", Avoid="", Verified="measured" },
            new Entry { Key="psu_box", Name="开关电源设备盒", Library="SPECIAL", Symbol="DC", Poles="-",
                Usage="24V 开关电源本体：ESS 24VDC_Supply 宏中 -TB1 即 DC 盒+DCP/DCP2 端子（2026-12-23 宏插入回读）；盒体四参 Create 设 LogicalArea 包围端子（同变频 DC 盒），主功能标识 -G1，端子 L/N/PE 入、+24V/0V/PE2 出用 DCP 同标识（下排 PE 须改代号 PE2，同设备同代号触发 check 重复错误）", Avoid="G22 是单相变换器符号（Tutorial Supply_24DC 宏 -TA1，引脚 (0,±8)/(16,±8)），无端子代号位、盒体小，模板不用；GBOX32 五引脚盒（ESS 宏中滤波/分配）语义未定不冒充电源", Verified="measured" },
            new Entry { Key="psu_terminal", Name="电源端子（设备盒连接点）", Library="SPECIAL", Symbol="DCP", Poles="1",
                Usage="开关电源端子 L/N/PE/+24V/0V：变体0引脚朝上接进电、变体2引脚朝下接出线（同 vfd_terminal 实测方向）", Avoid="代号不写 check_run 报无代号", Verified="measured" },
            new Entry { Key="fuse_1p", Name="熔断器单极", Library="GB_symbol", Symbol="F1", Poles="1",
                Usage="熔断器：引脚 (0,±4)（2026-12-23 沙盒放置实测）", Avoid="电源模板输出保护用 FA1 断路器不用熔断器（validate 对 F 系列报 FUSE_SYMBOL_PRESENT 提醒）；线圈回路不串保险", Verified="measured" },
            new Entry { Key="limit_switch_no", Name="限位开关 NO", Library="GB_symbol", Symbol="SSM", Poles="1",
                Usage="SOM 为 NC；接近开关 SSNS1/SONS1", Avoid="", Verified="exists" },
        };

        public static JArray ToJson(string query)
        {
            var arr = new JArray();
            foreach (var e in Entries)
            {
                if (!string.IsNullOrWhiteSpace(query))
                {
                    var q = query.Trim();
                    var hay = e.Key + " " + e.Name + " " + e.Symbol + " " + e.Usage;
                    if (hay.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                arr.Add(new JObject
                {
                    ["key"] = e.Key,
                    ["name"] = e.Name,
                    ["library"] = e.Library,
                    ["symbol"] = e.Symbol,
                    ["poles"] = e.Poles,
                    ["usage"] = e.Usage,
                    ["avoid"] = e.Avoid,
                    ["verified"] = e.Verified
                });
            }
            return arr;
        }

        public static string SymbolFor(string key)
        {
            foreach (var e in Entries)
                if (e.Key == key) return e.Symbol;
            return null;
        }

        public static string LibraryFor(string key)
        {
            foreach (var e in Entries)
                if (e.Key == key) return e.Library;
            return null;
        }

        /// <summary>
        /// 按库+符号名查目录。library 为空时只按符号名匹配。
        /// 返回 verified 等级（measured/exists/inferred），不在目录返回 null。
        /// 连接符号（SPECIAL 的 T 节点/转角/中断点）也在目录内。
        /// </summary>
        public static string VerifiedFor(string library, string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return null;
            var sym = symbol.Trim();
            foreach (var e in Entries)
            {
                if (!string.Equals(e.Symbol, sym,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(library)
                    && !string.Equals(e.Library, library.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                return e.Verified;
            }
            return null;
        }

        public static int Count { get { return Entries.Length; } }
    }
}
