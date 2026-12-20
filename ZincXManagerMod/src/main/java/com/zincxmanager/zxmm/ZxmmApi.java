package com.zincxmanager.zxmm;

import com.google.gson.JsonArray;           //导入JsonArray(背包格子数组)
import com.google.gson.JsonNull;            //导入JsonNull(空格子写成 null)
import com.google.gson.JsonObject;          //导入JsonObject(一份背包快照)

import java.io.BufferedReader;              //导入BufferedReader(按行读)
import java.io.IOException;                 //导入IOException(关连接时可能抛)
import java.io.InputStreamReader;           //导入InputStreamReader(字节流转文本)
import java.io.OutputStream;                //导入OutputStream(写回执)
import java.net.InetSocketAddress;          //导入InetSocketAddress(绑监听地址)
import java.net.ServerSocket;               //导入ServerSocket(监听端口)
import java.net.Socket;                     //导入Socket(单条连接)
import java.net.SocketTimeoutException;     //导入SocketTimeoutException(等令牌超时)
import java.nio.charset.StandardCharsets;   //导入StandardCharsets(UTF_8)
import java.util.ArrayList;                   //导入ArrayList(在线玩家列表)
import java.util.List;                      //导入List(列表接口)
import java.util.Locale;                    //导入Locale(名字统一转小写)
import java.util.Map;                       //导入Map(登录等待表)
import java.util.concurrent.CompletableFuture;   //导入CompletableFuture(延迟执行踢人/登录等待)
import java.util.concurrent.ConcurrentHashMap;   //导入ConcurrentHashMap(线程安全的登录等待表)
import java.util.concurrent.CopyOnWriteArrayList; //导入CopyOnWriteArrayList(连接列表,遍历时不怕被改)
import java.util.concurrent.TimeUnit;       //导入TimeUnit(等主线程用的 SECONDS)
import java.util.function.Supplier;         //导入Supplier(mc.submit 的入参)

import net.minecraft.core.registries.BuiltInRegistries;      //导入BuiltInRegistries(物品注册表,拿 minecraft:xxx 的 id)
import net.minecraft.network.chat.Component;                 //导入Component(踢人理由)
import net.minecraft.resources.ResourceLocation;             //导入ResourceLocation(把 minecraft:xxx 解析成键)
import net.minecraft.server.MinecraftServer;                 //导入MinecraftServer(回主线程/玩家表)
import net.minecraft.server.level.ServerPlayer;              //导入ServerPlayer(找在线玩家/坐标)
import net.minecraft.world.entity.EquipmentSlot;             //导入EquipmentSlot(装备栏槽位,背包满了才用)
import net.minecraft.world.entity.player.Inventory;          //导入Inventory(玩家背包,主背包 36 格)
import net.minecraft.world.item.Equipable;                   //导入Equipable(认哪些物品能穿在装备栏)
import net.minecraft.world.item.Item;                        //导入Item(物品注册表里的对象)
import net.minecraft.world.item.ItemStack;                   //导入ItemStack(背包里的一个格子)
import net.minecraft.world.item.Items;                       //导入Items(只用来认空气:给空气等于什么都没做)

/**
 * ZXMM ↔ ZXMS 的**专用通道**：ZXMM 监听(默认只听 127.0.0.1)，ZXMS 连上来并一直保持。
 *
 * <p>一条连接双向跑：</p>
 * <pre>
 * ZXMS → ZXMM   hello|令牌                       (配了 api.token 才有这一步)
 * ZXMM → ZXMS   id|本服编号|本服名称              握手通过后主动报一次身份
 * ZXMM → ZXMS   evt|joined|玩家名|IP            玩家进服事件
 * ZXMS → ZXMM   req|id|方法|参数…                下发任务
 * ZXMM → ZXMS   res|id|ok|结果 / res|id|err|原因  任务结果
 * ZXMS → ZXMM   joinok|玩家名                    (连接阶段放行回执，空结论=放行)
 * </pre>
 *
 * <p>ZXMM 这边**没有任何流程**：不查表、不判断、不缓存，只负责"上报进服"和"执行被调用的方法"。
 * ZXMS 没连上时什么都不做:不攒事件、不踢人、不提示 —— 玩家照常进服。</p>
 *
 * <p>兼容性：joinok 是后加的。旧 ZXMS 不发 joinok(玩家等满 3 秒按 check.offline 处理);
 * 旧 ZXMM 对首段不是 req 的行静默忽略。两端都要升级才有放行回执。</p>
 */
public final class ZxmmApi {

    /** 默认监听端口(ZXMM ↔ ZXMS 专用，和 25565 / 21000 都不共用)。 */
    public static final int DEFAULT_PORT = 21200;

    /** 已连上的 ZXMS 连接(通常一条，重连瞬间可能有两条)。 */
    private static final List<Socket> LINKS = new CopyOnWriteArrayList<>();

    /** 正在 configuration 阶段、等 ZXMS 结论的连接(名字小写 → 结论;空串 = 放行,非空 = 拒绝理由)。 */
    private static final Map<String, CompletableFuture<String>> LOGIN_WAITS = new ConcurrentHashMap<>();

    /** 当前 MinecraftServer(服务器启动后注入)。 */
    private static volatile MinecraftServer server;

    /** 监听只起一次：二次启动 / 重载时不能再 bind 同一个端口。 */
    private static volatile boolean started;

    private ZxmmApi() {
    }

    /** 注入服务器实例。 */
    public static void attach(MinecraftServer mcServer) {
        server = mcServer;
    }

    /**
     * 起监听线程 + 兜底看门狗。
     *
     * @param host      监听地址(默认 127.0.0.1，不对外网开放)
     * @param port      监听端口
     * @param token     共享令牌，空 = 不校验
     */
    public static void start(String host, int port, String token) {
        if (started) {
            ZxmmMod.LOGGER.info("[ZXMM] 专用通道已在 {}:{} 上运行，不再重复监听", host, port);
            return;
        }

        started = true;

        Thread listener = new Thread(() -> listen(host, port, token), "zxmm-api");
        listener.setDaemon(true);
        listener.start();

        ZxmmMod.LOGGER.info("[ZXMM] 与 ZXMS 的专用通道已启动，监听 {}:{}，令牌{}",                host, port, token.isEmpty() ? "未启用" : "已启用");
    }

    /** 把"玩家进服"推给所有已连上的 ZXMS；一条都没连上就什么都不做(不攒、不提示、不踢)。 */
    public static void pushJoined(String player, String ip) {
        if (LINKS.isEmpty()) {
            return;
        }

        if (deliver("evt|joined|" + player + "|" + ip)) {
            ZxmmMod.LOGGER.info("[ZXMM] 已上报进服: {}", player);
        }
    }

    /** 有没有已连上的 ZXMS(没有就别让玩家白等登录检查)。 */
    public static boolean hasLink() {
        return !LINKS.isEmpty();
    }

    /** 登记一个正在连接(configuration 阶段)的玩家;ZXMS 要踢他时,这个 future 会带着理由完成。 */
    public static CompletableFuture<String> beginLoginWait(String player) {
        var future = new CompletableFuture<String>();
        LOGIN_WAITS.put(player.toLowerCase(Locale.ROOT), future);
        return future;
    }

    /** 结束等待(不管有没有结论)。 */
    public static void endLoginWait(String player) {
        LOGIN_WAITS.remove(player.toLowerCase(Locale.ROOT));
    }

    /**
     * 放行回执:把还在等结论的登录等待以空串完成(空串 = 放行,非空 = 拒绝理由)。
     * 只碰 LOGIN_WAITS;未知玩家/重复/已超时/已被踢的忽略,不碰 MC 状态,也不回任何行。
     */
    private static void allowLogin(String player) {
        String name = player.trim();
        if (name.isEmpty()) {
            return;
        }

        var waiter = LOGIN_WAITS.remove(name.toLowerCase(Locale.ROOT));
        if (waiter != null && waiter.complete("")) {
            ZxmmMod.LOGGER.info("[ZXMM] ZXMS 已放行 {}，继续进服", name);
        }
    }

    /** 把"玩家正在连接(configuration 阶段)"推给 ZXMS;没连上就什么都不做(不等待、不提示)。 */
    public static void pushJoining(String player, String ip) {
        if (LINKS.isEmpty()) {
            return;
        }

        deliver("evt|joining|" + player + "|" + ip);
    }

    /** 监听并保持连接；bind/accept 失败 3 秒后重试，不会一辈子哑掉。 */
    private static void listen(String host, int port, String token) {
        while (true) {
            try (ServerSocket serverSocket = new ServerSocket()) {
                serverSocket.setReuseAddress(true);
                serverSocket.bind(new InetSocketAddress(host, port));

                while (true) {
                    Socket client = serverSocket.accept();
                    client.setTcpNoDelay(true);
                    client.setKeepAlive(true);

                    Thread worker = new Thread(() -> serve(client, token), "zxmm-api-conn");
                    worker.setDaemon(true);
                    worker.start();
                }
            } catch (Exception e) {
                ZxmmMod.LOGGER.warn("[ZXMM] 专用通道监听 {}:{} 失败({})，3 秒后重试", host, port, e.toString());
                try {
                    Thread.sleep(3000);
                } catch (InterruptedException interrupted) {
                    Thread.currentThread().interrupt();
                    return;
                }
            }
        }
    }

    /** 单条连接：先验令牌(配了才有)，再逐行读 ZXMS 的任务，执行完回一行结果。 */
    private static void serve(Socket client, String token) {
        String peer = String.valueOf(client.getRemoteSocketAddress());

        try (Socket socket = client;
             BufferedReader in = new BufferedReader(
                     new InputStreamReader(socket.getInputStream(), StandardCharsets.UTF_8))) {

            OutputStream out = socket.getOutputStream();

            // 有令牌就必须先收到 hello|令牌，否则本机任何程序都能冒充 ZXMS 下发踢人
            if (!token.isEmpty()) {
                String hello;
                socket.setSoTimeout(5000);
                try {
                    hello = in.readLine();
                } finally {
                    socket.setSoTimeout(0);
                }

                if (hello == null || !hello.trim().equals("hello|" + token)) {
                    ZxmmMod.LOGGER.warn("[ZXMM] 拒绝未通过令牌校验的连接: {}", peer);
                    return;
                }
            }

            // 先报身份再进连接列表：ZXMS 读到的第一行一定是 id|…，不会和进服事件抢顺序
            try {
                out.write(("id|" + ZxmmConfig.serverId + "|" + ZxmmConfig.serverName + "\n")
                        .getBytes(StandardCharsets.UTF_8));
                out.flush();
                ZxmmMod.LOGGER.info("[ZXMM] 已上报服务器身份: {}|{} -> {}", ZxmmConfig.serverId, ZxmmConfig.serverName, peer);
            } catch (IOException e) {
                // 身份报不出去不影响收任务，ZXMS 侧会按「未知服务器」处理
                ZxmmMod.LOGGER.warn("[ZXMM] 上报服务器身份失败,连接继续: {}", e.toString());
            }

            LINKS.add(socket);
            ZxmmMod.LOGGER.info("[ZXMM] ZXMS 已连上专用通道: {}", peer);

            String line;
            while ((line = in.readLine()) != null) {
                String reply = execute(socket, line.trim());
                if (reply != null) {
                    out.write((reply + "\n").getBytes(StandardCharsets.UTF_8));
                    out.flush();
                }
            }
        } catch (SocketTimeoutException e) {
            ZxmmMod.LOGGER.warn("[ZXMM] 连接 {} 5 秒内没上报令牌，已断开", peer);
        } catch (Exception e) {
            ZxmmMod.LOGGER.info("[ZXMM] 专用通道连接结束: {}", e.toString());
        } finally {
            dropLink(client, null);
        }
    }

    /**
     * 执行一条任务。
     *
     * @param link 发这条请求的连接；持续输出要按连接订阅，所以必须带着它走（ThreadLocal 在异步里会丢）
     * @param line 收到的整行 {@code req|id|方法|参数…}
     */
    private static String execute(Object link, String line) {
        // 放行回执不带请求 id,也不回任何行
        if (line.startsWith("joinok|")) {
            allowLogin(line.substring("joinok|".length()));
            return null;
        }

        String[] parts = line.split("\\|", -1);

        // 期望格式: req|id|方法|参数…
        if (parts.length < 3 || !"req".equals(parts[0])) {
            return null;
        }

        String id = parts[1];
        String method = parts[2];

        try {
            return switch (method) {
                case "kick" -> {
                    String who = arg(parts, 3);
                    String why = rest(parts, 4);
                    Boolean done = onServer(() -> kick(who, why));
                    yield done == null ? fail(id, "服务器主线程忙，踢人没执行")
                            : done ? reply(id, "已踢出")
                            : fail(id, "没有这个在线玩家");
                }
                case "list" -> reply(id, listPlayers());
                case "info" -> reply(id, playerInfo(arg(parts, 3)));
                case "say" -> {
                    String text = rest(parts, 3);
                    yield text.isEmpty() ? fail(id, "广播内容是空的") : reply(id, say(text));
                }
                case "online" -> reply(id, online(arg(parts, 3)) ? "1" : "0");
                case "console" -> {
                    String command = rest(parts, 3);   //命令本身带空格，拼回来走原版命令分发，不当聊天发
                    if (command.isEmpty()) {
                        yield fail(id, "命令是空的");
                    }

                    ConsoleBridge.Result result = onServer(() -> ConsoleBridge.run(command));
                    if (result == null) {
                        yield fail(id, "服务器主线程忙，命令没执行");
                    }

                    if (!result.ok()) {
                        yield fail(id, result.text());   //解析不过(命令不存在/参数不对)必须回 err,不能混在 ok 的结果里
                    }

                    String output = result.text();
                    yield reply(id, output.isBlank() ? "已执行" : output);   //命令没往控制台打东西时给个明确回执
                }
                case "config" -> {
                    // ZXMS 发的是 文件相对路径|键|值 三段；值可能为空(空 = 清掉值)，所以逐段取，不能用 rest
                    String file = arg(parts, 3);         //相对服务器目录的文件路径
                    String key = arg(parts, 4);          //要改的键
                    String val = arg(parts, 5);          //新值

                    MinecraftServer mc = server;
                    if (mc == null) {
                        yield fail(id, "服务器还没起来");
                    }

                    yield reply(id, ConfigFileWriter.set(mc.getServerDirectory(), file, key, val));
                }
                case "console.tap" -> {
                    boolean on = "1".equals(arg(parts, 3));
                    ConsoleBridge.tap(link, on);   //只给发请求的这条连接订阅，别的连接不该白拿控制台输出
                    yield reply(id, on ? "持续输出已开" : "持续输出已关");
                }
                case "inv" -> {
                    String who = arg(parts, 3).trim();   //玩家名
                    if (who.isEmpty()) {
                        yield fail(id, "没带玩家名");
                    }

                    // 背包是主线程独占的,只能在主线程读
                    String json = onServer(() -> inventoryJson(who));
                    if (json == null) {
                        yield fail(id, "服务器主线程忙，背包没读到");
                    }

                    // 空串 = 人不在线;JSON 本身永远不是空串,不用另设标志
                    yield json.isEmpty() ? fail(id, "玩家不在线：" + who) : reply(id, json);
                }
                case "give" -> {
                    String who = arg(parts, 3).trim();        //玩家名
                    String itemId = arg(parts, 4).trim();     //物品 ID,如 minecraft:stone
                    String countText = arg(parts, 5).trim();  //数量
                    String slotText = arg(parts, 6).trim();   //可选:0-35 的格子下标

                    if (who.isEmpty()) {
                        yield fail(id, "没带玩家名");
                    }

                    if (itemId.isEmpty()) {
                        yield fail(id, "没带物品ID");
                    }

                    int count = parsePositive(countText);
                    if (count < 1) {
                        yield fail(id, "数量不对：" + (countText.isEmpty() ? "空" : countText));
                    }

                    int slot = slotText.isEmpty() ? -1 : parseSlot(slotText);
                    if (!slotText.isEmpty() && slot < 0) {
                        yield fail(id, "格子下标不对：" + slotText);
                    }

                    // 背包是主线程独占的,只能在主线程改
                    Outcome outcome = onServer(() -> give(who, itemId, count, slot));
                    yield outcome == null ? fail(id, "服务器主线程忙，物品没给出去")
                            : outcome.ok() ? reply(id, outcome.text())
                            : fail(id, outcome.text());
                }
                case "take" -> {
                    String who = arg(parts, 3).trim();        //玩家名
                    String itemId = arg(parts, 4).trim();     //物品 ID,如 minecraft:stone
                    String countText = arg(parts, 5).trim();  //数量
                    String slotText = arg(parts, 6).trim();   //可选:0-35 的格子下标

                    if (who.isEmpty()) {
                        yield fail(id, "没带玩家名");
                    }

                    if (itemId.isEmpty()) {
                        yield fail(id, "没带物品ID");
                    }

                    int count = parsePositive(countText);
                    if (count < 1) {
                        yield fail(id, "数量不对：" + (countText.isEmpty() ? "空" : countText));
                    }

                    int slot = slotText.isEmpty() ? -1 : parseSlot(slotText);
                    if (!slotText.isEmpty() && slot < 0) {
                        yield fail(id, "格子下标不对：" + slotText);
                    }

                    Outcome outcome = onServer(() -> take(who, itemId, count, slot));
                    yield outcome == null ? fail(id, "服务器主线程忙，物品没取走")
                            : outcome.ok() ? reply(id, outcome.text())
                            : fail(id, outcome.text());
                }
                case "ping" -> reply(id, "pong");
                default -> fail(id, "没有这个方法: " + method);
            };
        } catch (Exception e) {
            return fail(id, e.getMessage() == null ? e.toString() : e.getMessage());
        }
    }

    /** 成功回包。 */
    private static String reply(String id, String result) {
        return "res|" + id + "|ok|" + result;
    }

    /** 失败回包：ZXMS 靠 ok/err 判断这件事到底有没有做成。 */
    private static String fail(String id, String reason) {
        return "res|" + id + "|err|" + reason;
    }

    /** 取一个参数(越界给空串)。 */
    private static String arg(String[] parts, int index) {
        return index < parts.length ? parts[index] : "";
    }

    /** 把第 index 段之后的全部拼回去(理由/广播里的 '|' 不该被截掉)。 */
    private static String rest(String[] parts, int index) {
        if (index >= parts.length) {
            return "";
        }

        StringBuilder sb = new StringBuilder(parts[index]);
        for (int i = index + 1; i < parts.length; i++) {
            sb.append('|').append(parts[i]);
        }

        return sb.toString();
    }

    /** 进服后至少等这么多 tick 再踢:客户端还在加载世界时断开,它只显示 Internal Exception,看不到理由。 */
    private static final int KICK_SETTLE_TICKS = 40;

    /** 踢人(必须在服务器主线程调用)。刚进服的玩家先等一会儿,让客户端把世界加载完,理由才显示得出来。 */
    private static boolean kick(String player, String reason) {
        String text = reason == null || reason.isEmpty() ? "被服务器移出" : reason;

        // 还在 configuration 阶段(没有 ServerPlayer):直接完成那条登录等待,断开登录连接
        var waiter = LOGIN_WAITS.remove(player.toLowerCase(Locale.ROOT));
        if (waiter != null) {
            waiter.complete(text);
            ZxmmMod.LOGGER.info("[ZXMM] 在连接阶段拒绝 {}：{}", player, text);
            return true;
        }

        ServerPlayer target = findPlayer(player);
        if (target == null) {
            return false;
        }

        int waited = target.tickCount;   //玩家进服后过了多少 tick
        if (waited < KICK_SETTLE_TICKS) {
            long delayMs = (KICK_SETTLE_TICKS - waited) * 50L;
            ZxmmMod.LOGGER.info("[ZXMM] 玩家刚进服 {} tick,推迟 {} ms 再踢: {}", waited, delayMs, player);
            CompletableFuture.delayedExecutor(delayMs, TimeUnit.MILLISECONDS)
                    .execute(() -> onServer(() -> kickNow(player, text)));
            return true;
        }

        return kickNow(player, text);
    }

    /** 真的断开连接(必须在服务器主线程调用)。 */
    private static boolean kickNow(String player, String reason) {
        ServerPlayer target = findPlayer(player);
        if (target == null) {
            return false;
        }

        String text = reason == null || reason.isEmpty() ? "被服务器移出" : reason;
        target.connection.disconnect(Component.literal(text));

        ZxmmMod.LOGGER.info("[ZXMM] 按 ZXMS 指令踢出 {}：{}", player, text);
        return true;
    }

    /** 在线玩家列表(逗号分隔)。 */
    private static String listPlayers() {
        String names = onServer(() -> {
            List<String> list = new ArrayList<>();
            for (ServerPlayer player : server.getPlayerList().getPlayers()) {
                list.add(player.getGameProfile().getName());
            }

            return String.join(",", list);
        });

        return names == null ? "" : names;
    }

    /** 玩家信息：名|维度|X|Y|Z；不在线给空串。 */
    private static String playerInfo(String player) {
        String info = onServer(() -> {
            ServerPlayer target = findPlayer(player);
            if (target == null) {
                return "";
            }

            return target.getGameProfile().getName()
                    + "|" + target.level().dimension().location()
                    + "|" + Math.round(target.getX())
                    + "|" + Math.round(target.getY())
                    + "|" + Math.round(target.getZ());
        });

        return info == null ? "" : info;
    }

    /** 全服广播。 */
    private static String say(String text) {
        Boolean done = onServer(() -> {
            server.getPlayerList().broadcastSystemMessage(Component.literal(text), false);
            return true;
        });

        return done == null ? "服务器主线程忙，没广播" : "已广播";
    }

    /** 玩家在不在线。 */
    private static boolean online(String player) {
        Boolean found = onServer(() -> findPlayer(player) != null);
        return Boolean.TRUE.equals(found);
    }

    /**
     * 主背包 36 格(0-8 快捷栏、9-35 背包)的快照,JSON 一行。
     *
     * <p>空格子写成 {@code null},调用方不用猜"count 为 0"是不是空格;
     * 显示名是尽力取,取不到就省掉这个字段 —— 名字不该拖住整包数据。</p>
     *
     * @param player 玩家名
     * @return JSON 串;玩家不在线返回空串(必须在服务器主线程调用)
     */
    private static String inventoryJson(String player) {
        ServerPlayer target = findPlayer(player);
        if (target == null) {
            return "";
        }

        Inventory inventory = target.getInventory();

        JsonObject root = new JsonObject();
        root.addProperty("player", target.getGameProfile().getName());
        root.addProperty("size", Inventory.INVENTORY_SIZE);

        JsonArray slots = new JsonArray();
        for (int slot = 0; slot < Inventory.INVENTORY_SIZE; slot++) {
            ItemStack stack = inventory.getItem(slot);
            if (stack.isEmpty()) {
                slots.add(JsonNull.INSTANCE);
                continue;
            }

            JsonObject entry = new JsonObject();
            entry.addProperty("slot", slot);
            entry.addProperty("id", BuiltInRegistries.ITEM.getKey(stack.getItem()).toString());
            entry.addProperty("count", stack.getCount());

            String name = hoverName(stack);
            if (!name.isEmpty()) {
                entry.addProperty("name", name);
            }

            slots.add(entry);
        }

        root.add("slots", slots);

        // Gson 输出单行、转义在串内做完,拼进 res|... 不会把行协议撑破
        return root.toString();
    }

    /** 物品显示名(服务端拿到的通常是自定义名或英文名);取不到给空串。 */
    private static String hoverName(ItemStack stack) {
        try {
            String name = stack.getHoverName().getString();
            return name == null ? "" : name;
        } catch (Exception e) {
            return "";
        }
    }

    /** 一次给/取物品的结果:成功带 JSON,失败带一句原因。 */
    private record Outcome(boolean ok, String text) {
    }

    /** 数量必须是正整数;不是就给 -1,由调用处回 err。 */
    private static int parsePositive(String text) {
        try {
            int value = Integer.parseInt(text);
            return value > 0 ? value : -1;
        } catch (NumberFormatException e) {
            return -1;
        }
    }

    /** 格子下标 0-35;越界或不是数字给 -1。 */
    private static int parseSlot(String text) {
        try {
            int value = Integer.parseInt(text);
            return value >= 0 && value < Inventory.INVENTORY_SIZE ? value : -1;
        } catch (NumberFormatException e) {
            return -1;
        }
    }

    /**
     * 按物品 ID 找物品;ID 写法不合法、注册表里没有、或者给的是空气,都给 null。
     *
     * <p>ITEM 是 DefaultedRegistry:不认识的键 {@code get()} 会回 air 而不是 null,
     * 所以必须先 {@code containsKey} 判存在,不然 minecraft:不存在 会被当成空气放进去。</p>
     */
    private static Item findItem(String rawItem) {
        ResourceLocation key = ResourceLocation.tryParse(rawItem);
        if (key == null) {
            return null;
        }

        Item item = BuiltInRegistries.ITEM.containsKey(key) ? BuiltInRegistries.ITEM.get(key) : null;

        // 空气在注册表里是真项,但「给空气」「拿空气」都等于什么都没做,统一当无效物品拦掉;
        // 不拦的话 give 会回 ok 却一个都没给进去
        return item == null || item == Items.AIR ? null : item;
    }

    /**
     * 这件物品能进哪些装备栏格子:先它自己的盔甲槽,再副手。
     *
     * <p>盔甲靠 Equipable 认;工具/武器不是 Equipable,但它们都带耐久,放副手能直接用。
     * 石头这种既不能穿也不带耐久的按"不是装备"处理,背包满了就直接报满。</p>
     */
    private static List<EquipmentSlot> equipmentSlots(ItemStack template) {
        List<EquipmentSlot> slots = new ArrayList<>(2);

        Equipable equipable = Equipable.get(template);
        if (equipable != null && equipable.getEquipmentSlot().getType() == EquipmentSlot.Type.HUMANOID_ARMOR) {
            slots.add(equipable.getEquipmentSlot());
        }

        if (equipable != null || template.isDamageableItem()) {
            slots.add(EquipmentSlot.OFFHAND);
        }

        return slots;
    }

    /**
     * 算这 36 格各放几个:指定格子先放满,再堆同种物品,最后找空格子。
     *
     * <p>只算不写 —— 调用方先看账算平不平,平了才动背包。</p>
     *
     * @param slots    背包 36 格(直接传 {@code Inventory.items})
     * @param item     要放的物品
     * @param max      单格堆叠上限
     * @param count    要放多少
     * @param wantSlot 指定格子;-1 = 不指定
     * @return 每项 {格子下标, 放几个};指定格子里是别的物品时返回 null
     */
    private static List<int[]> planPut(List<ItemStack> slots, Item item, int max, int count, int wantSlot) {
        if (wantSlot >= 0) {
            ItemStack current = slots.get(wantSlot);
            if (!current.isEmpty() && !current.is(item)) {
                return null;   //这一格是别人的东西,别覆盖
            }
        }

        List<int[]> plan = new ArrayList<>();
        int left = count;

        if (wantSlot >= 0) {
            int put = Math.min(left, max - slots.get(wantSlot).getCount());
            if (put > 0) {
                plan.add(new int[] { wantSlot, put });
                left -= put;
            }
        }

        for (int pass = 0; pass < 2 && left > 0; pass++) {
            for (int slot = 0; slot < slots.size() && left > 0; slot++) {
                if (slot == wantSlot) {
                    continue;   //指定格子上面算过了
                }

                ItemStack stack = slots.get(slot);
                boolean usable = pass == 0 ? (!stack.isEmpty() && stack.is(item)) : stack.isEmpty();
                if (!usable) {
                    continue;
                }

                int put = Math.min(left, max - stack.getCount());
                if (put > 0) {
                    plan.add(new int[] { slot, put });
                    left -= put;
                }
            }
        }

        return plan;
    }

    /** 挑格子的结果:plan 非空 = 要删这些格子;plan 为 null 时 error 是回给 ZXMS 的原因。 */
    private record Slice(List<int[]> plan, String error) {
    }

    /**
     * 算从这 36 格里删哪几个、各删几个。
     *
     * <p>不够就整笔不做 —— 数量不足时删一半,比直接失败更难交代。</p>
     *
     * @param slots    背包 36 格(直接传 {@code Inventory.items})
     * @param item     要拿走的物品
     * @param count    要拿走多少
     * @param wantSlot 只处理这个格子;-1 = 全背包找
     * @param rawItem  原始物品 ID(报错时原样回给调用方)
     * @param player   玩家名(报错时带上)
     * @return 能删够就给格子表;删不够给 error
     */
    private static Slice planTake(List<ItemStack> slots, Item item, int count, int wantSlot,
                                  String rawItem, String player) {
        if (wantSlot >= 0) {
            ItemStack stack = slots.get(wantSlot);
            if (!stack.is(item)) {
                return new Slice(null, "该格子没有" + rawItem + "：" + wantSlot);
            }

            if (stack.getCount() < count) {
                return new Slice(null, "数量不足：要有 " + count + " 个，实际 " + stack.getCount() + " 个");
            }

            return new Slice(List.of(new int[] { wantSlot, count }), null);
        }

        int total = 0;
        for (ItemStack stack : slots) {
            if (!stack.isEmpty() && stack.is(item)) {
                total += stack.getCount();
            }
        }

        if (total == 0) {
            return new Slice(null, "背包里没有" + rawItem + "：" + player);
        }

        if (total < count) {
            return new Slice(null, "数量不足：要有 " + count + " 个，实际 " + total + " 个");
        }

        List<int[]> plan = new ArrayList<>();
        int left = count;
        for (int slot = 0; slot < slots.size() && left > 0; slot++) {
            ItemStack stack = slots.get(slot);
            if (stack.isEmpty() || !stack.is(item)) {
                continue;
            }

            int cut = Math.min(left, stack.getCount());
            plan.add(new int[] { slot, cut });
            left -= cut;
        }

        return new Slice(plan, null);
    }

    /**
     * 给玩家物品。
     *
     * <p>先把"放到哪几格、各放几个"算清楚,算不平就一格都不动 ——
     * 留下半截物品比直接失败更难收拾,所以写入永远放在最后一步。</p>
     *
     * @param player   玩家名
     * @param rawItem  物品 ID,如 minecraft:stone
     * @param count    数量(正整数)
     * @param wantSlot 指定格子 0-35;-1 = 不指定,由这里找位置
     * @return 成功带 JSON(给了多少、进哪些格子);失败带原因(必须在服务器主线程调用)
     */
    private static Outcome give(String player, String rawItem, int count, int wantSlot) {
        ServerPlayer target = findPlayer(player);
        if (target == null) {
            return new Outcome(false, "玩家不在线：" + player);
        }

        Item item = findItem(rawItem);
        if (item == null) {
            return new Outcome(false, "没有这个物品：" + rawItem);
        }

        ItemStack template = new ItemStack(item);
        int max = Math.max(1, template.getMaxStackSize());   //单格上限:64 / 16 / 1
        Inventory inventory = target.getInventory();

        // 每项 = {格子下标, 放几个};null = 指定格子里是别的物品,不能覆盖
        List<int[]> plan = planPut(inventory.items, item, max, count, wantSlot);
        if (plan == null) {
            return new Outcome(false, "该格子已有其他物品：" + wantSlot);
        }

        int left = count;
        for (int[] entry : plan) {
            left -= entry[1];
        }

        // 背包塞不下了才动装备栏;不是装备类就别硬塞,直接报满
        List<EquipmentSlot> equipPlan = new ArrayList<>();
        List<Integer> equipCounts = new ArrayList<>();
        for (EquipmentSlot slot : equipmentSlots(template)) {
            if (left <= 0) {
                break;
            }

            if (!target.canUseSlot(slot) || !target.getItemBySlot(slot).isEmpty()) {
                continue;
            }

            int put = Math.min(left, slot.isArmor() ? 1 : max);   //盔甲槽只装一个
            equipPlan.add(slot);
            equipCounts.add(put);
            left -= put;
        }

        if (left > 0) {
            return new Outcome(false, "玩家背包满了：" + player);
        }

        // 账算平了才真写
        for (int[] entry : plan) {
            ItemStack stack = inventory.getItem(entry[0]);
            if (stack.isEmpty()) {
                inventory.setItem(entry[0], new ItemStack(item, entry[1]));
            } else {
                stack.grow(entry[1]);
            }
        }

        JsonArray equipDone = new JsonArray();
        for (int i = 0; i < equipPlan.size(); i++) {
            EquipmentSlot slot = equipPlan.get(i);
            target.setItemSlot(slot, new ItemStack(item, equipCounts.get(i)));

            JsonObject one = new JsonObject();
            one.addProperty("slot", slot.getName());
            one.addProperty("count", equipCounts.get(i));
            equipDone.add(one);
        }

        target.containerMenu.broadcastChanges();   //不推一次,客户端背包还显示改之前的

        JsonObject root = new JsonObject();
        root.addProperty("player", target.getGameProfile().getName());
        root.addProperty("item", BuiltInRegistries.ITEM.getKey(item).toString());
        root.addProperty("requested", count);
        root.addProperty("given", count);

        JsonArray slots = new JsonArray();
        for (int[] entry : plan) {
            JsonObject one = new JsonObject();
            one.addProperty("slot", entry[0]);
            one.addProperty("count", entry[1]);
            slots.add(one);
        }

        root.add("slots", slots);
        root.add("equipment", equipDone);
        return new Outcome(true, root.toString());
    }

    /**
     * 从玩家主背包拿走物品。
     *
     * <p>先核对总数够不够,够了才删 —— 数量不足时一格都不动,不做部分移除。</p>
     *
     * @param player   玩家名
     * @param rawItem  物品 ID,如 minecraft:stone
     * @param count    数量(正整数)
     * @param wantSlot 只处理这个格子 0-35;-1 = 全背包找
     * @return 成功带 JSON(拿走多少、从哪些格子拿的);失败带原因(必须在服务器主线程调用)
     */
    private static Outcome take(String player, String rawItem, int count, int wantSlot) {
        ServerPlayer target = findPlayer(player);
        if (target == null) {
            return new Outcome(false, "玩家不在线：" + player);
        }

        Item item = findItem(rawItem);
        if (item == null) {
            return new Outcome(false, "没有这个物品：" + rawItem);
        }

        Inventory inventory = target.getInventory();

        // 每项 = {格子下标, 删几个};plan 为 null 表示这笔不能做,按 error 报错
        Slice slice = planTake(inventory.items, item, count, wantSlot, rawItem, player);
        if (slice.plan() == null) {
            return new Outcome(false, slice.error());
        }

        List<int[]> plan = slice.plan();

        // 数量和格子都核对完了才真删
        for (int[] entry : plan) {
            ItemStack stack = inventory.getItem(entry[0]);
            int rest = stack.getCount() - entry[1];
            if (rest <= 0) {
                inventory.setItem(entry[0], ItemStack.EMPTY);
            } else {
                stack.setCount(rest);
            }
        }

        target.containerMenu.broadcastChanges();   //不推一次,客户端背包还显示改之前的

        JsonObject root = new JsonObject();
        root.addProperty("player", target.getGameProfile().getName());
        root.addProperty("item", BuiltInRegistries.ITEM.getKey(item).toString());
        root.addProperty("requested", count);
        root.addProperty("taken", count);

        JsonArray slots = new JsonArray();
        for (int[] entry : plan) {
            JsonObject one = new JsonObject();
            one.addProperty("slot", entry[0]);
            one.addProperty("count", entry[1]);
            slots.add(one);
        }

        root.add("slots", slots);
        return new Outcome(true, root.toString());
    }

    /** 按名字找在线玩家(必须在服务器主线程调用)。 */
    private static ServerPlayer findPlayer(String name) {
        MinecraftServer mc = server;
        if (mc == null || name == null || name.isEmpty()) {
            return null;
        }

        return mc.getPlayerList().getPlayerByName(name);
    }

    /**
     * 把一段"碰 MC 状态"的活儿丢回服务器主线程执行。
     *
     * <p>玩家表、玩家坐标都是主线程独占的，从 API 线程直接读会撞上 ConcurrentModificationException；
     * 这里统一 {@code submit} 回主线程，最多等 3 秒。</p>
     */
    private static <T> T onServer(Supplier<T> task) {
        MinecraftServer mc = server;
        if (mc == null) {
            return null;
        }

        if (mc.isSameThread()) {
            return task.get();
        }

        try {
            return mc.submit(task).get(3, TimeUnit.SECONDS);
        } catch (Exception e) {
            ZxmmMod.LOGGER.warn("[ZXMM] 主线程任务没做完: {}", e.toString());
            return null;
        }
    }

    /** 往所有已连上的 ZXMS 写一行；一条都没写成功返回 false。 */
    static boolean deliver(String line) {
        boolean any = false;

        for (Socket socket : LINKS) {
            if (deliverTo(socket, line)) {
                any = true;
            }
        }

        return any;
    }

    /**
     * 只往指定的那一条连接写一行（持续控制台输出用，别把日志洒给所有连进来的进程）。
     *
     * @param link 连接对象（就是 21200 上那个 Socket）
     * @param line 要写的整行，自带 "\n" 由这里补
     * @return 写成功 true；写不出去时这条连接会被摘掉并返回 false
     */
    static boolean deliverTo(Object link, String line) {
        if (!(link instanceof Socket socket)) {
            return false;
        }

        try {
            OutputStream out = socket.getOutputStream();
            out.write((line + "\n").getBytes(StandardCharsets.UTF_8));
            out.flush();
            return true;
        } catch (Exception e) {
            dropLink(socket, e);
            return false;
        }
    }

    /**
     * 摘掉一条连接：从连接列表里删掉、取消它的持续输出订阅、关掉 socket。
     *
     * <p>不取消订阅会泄漏 —— appender 还挂着，日志还在往一个已经断开的 socket 上写。
     * 连接正常结束和写失败两条路都走这里，保证只有一处清理。</p>
     *
     * @param socket 要摘掉的连接
     * @param cause  写失败的原因；null = 连接正常结束（不用告警）
     */
    private static void dropLink(Socket socket, Exception cause) {
        LINKS.remove(socket);
        ConsoleBridge.tap(socket, false);

        if (cause != null) {
            ZxmmMod.LOGGER.warn("[ZXMM] 写专用通道失败，连接已移出: {}", cause.toString());
        }

        try {
            socket.close();
        } catch (IOException ignored) {
            // 已经断了，关不掉无所谓
        }
    }

}
