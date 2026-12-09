package com.zincxmanager.zxmm;

import java.io.IOException;                 //导入IOException(读写配置失败)
import java.io.InputStream;                 //导入InputStream(读配置文件)
import java.io.InputStreamReader;           //导入InputStreamReader(按 UTF-8 读配置)
import java.nio.charset.StandardCharsets;   //导入StandardCharsets(UTF_8)
import java.nio.file.Files;                 //导入Files(读/写/建目录)
import java.nio.file.Path;                  //导入Path(配置路径)
import java.util.List;                      //导入List(废弃键列表)
import java.util.Properties;                //导入Properties(键值容器)

/**
 * 模组配置：放在服务端目录的 <c>config/zxmm.properties</c>。
 *
 * <p>只保留真正会生效的键。以前那几个 {@code zxms.host} / {@code zxms.port} /
 * {@code check.remember} 从来没被读过（ZXMM 不往外连、登录数组在 ZXMS 那边），已删除。</p>
 */
public final class ZxmmConfig {

    /** 配置文件位置(相对服务端工作目录)。 */
    private static final Path FILE = Path.of("config", "zxmm.properties");

    /** 已经废弃的旧键：读到就从文件里删掉。 */
    private static final List<String> OBSOLETE = List.of(
            "zxms.host", "zxms.port", "check.remember", "check.failopen", "check.grace");

    /** 本服编号：9 位正整数，首次启动生成后写回配置；0 表示还没生成。 */
    public static long serverId;

    /** 本服显示名：空 = 由 ZXMS 用编号兜底显示(这里不判断)。 */
    public static String serverName = "";

    /** ZXMS 连进来的地址。默认只听本机，别改 0.0.0.0。 */
    public static String host = "127.0.0.1";

    /** ZXMS 连进来的端口。 */
    public static int port = ZxmmApi.DEFAULT_PORT;

    /** 和 ZXMS 的共享令牌；空 = 不校验。 */
    public static String token = "";

    /** 总开关：false = 完全不校验(调试用)。 */
    public static boolean enabled = true;

    /** 控制台执行方式：0 = ZXMM 桥接(21200 直接执行)，1 = RCON；只上报给 ZXMS 对齐，这里不据此判断。 */
    public static int consoleMode = 0;

    /** 连不上 ZXMS 时：0 = 不管，照常放行；1 = 拒绝登录(默认)。 */
    public static int offlineMode = 1;

    private ZxmmConfig() {
    }

    /** 读配置；缺项补默认值并写回文件(不覆盖已改过的值)。 */
    public static void load() {
        Properties props = new Properties();
        boolean existed = Files.exists(FILE);

        if (existed) {
            // 文件是本类用 UTF-8 写的，这里也必须按 UTF-8 读，否则中文 server.name 会变乱码
            try (InputStream in = Files.newInputStream(FILE)) {
                props.load(new InputStreamReader(in, StandardCharsets.UTF_8));
            } catch (IOException e) {
                ZxmmMod.LOGGER.warn("[ZXMM] 读配置失败,用默认值: {}", e.toString());
                return;
            }
        }

        host = text(props, "api.host", host);
        port = clamp(number(props, "api.port", port), port);
        token = text(props, "api.token", token);
        enabled = flag(props, "check.enabled", enabled);
        // 只有明确写 0 才放行；缺项、写错、写别的数都按默认的 1(拒绝)，别让一个笔误把校验关掉
        offlineMode = number(props, "check.offline", offlineMode) == 0 ? 0 : 1;
        consoleMode = number(props, "console.mode", consoleMode) == 1 ? 1 : 0;

        serverId = longNumber(props, "server.id", serverId);
        serverName = text(props, "server.name", "");

        // 编号缺失 / 被改成非正数：生成一个 9 位正整数，下面随配置一起落盘
        boolean generated = serverId <= 0;
        if (generated) {
            serverId = 100000000L + (long) (Math.random() * 899999999L);   //9 位正整数
            ZxmmMod.LOGGER.info("[ZXMM] 已生成服务器编号: {}", serverId);
        }

        // 文件缺失 / 有旧键 / 还没有新键 / 刚生成编号：重写一份带注释的规范文件
        if (generated || !existed || !props.containsKey("api.token") || !props.containsKey("console.mode")
                || !props.containsKey("check.offline") || OBSOLETE.stream().anyMatch(props::containsKey)) {
            save();
        }
    }

    /** 把当前值写成带注释的配置文件(可读中文，不用 Properties.store 的转义)。 */
    private static void save() {
        String text = """
                # ZXMM 配置：本服身份、ZXMS 连哪里、断线时怎么处理、要不要校验令牌
                # 改完重启服务器生效；文件只在这里补全，不会覆盖你手改过的值

                # 本服编号：首次启动自动生成 9 位正整数，连上 ZXMS 后主动上报；删掉这行会重新生成
                server.id=%d
                # 本服显示名：可空，留空由 ZXMS 用编号兜底显示；不写这行也等于留空
                server.name=%s

                # ZXMS 连进来的地址。默认只允许本机；改成 0.0.0.0 等于把「踢人」接口开到公网
                api.host=%s
                api.port=%d

                # 和 ZXMS 的共享令牌：两边都填才校验，空 = 不校验
                api.token=%s

                # 总开关：false = 完全不校验(调试用)
                check.enabled=%s

                # 连不上 ZXMS 时怎么处理：0 = 不管，照常放行；1 = 拒绝登录(默认)
                # 连上了但 3 秒没结论也按「连不上」算
                check.offline=%d

                # 控制台执行方式：0 = ZXMM 桥接(21200 直接执行命令)，1 = RCON
                # 这里只上报给 ZXMS 做对齐，ZXMM 不按这个值判断任何东西
                console.mode=%d
                """.formatted(serverId, serverName, host, port, token, enabled, offlineMode, consoleMode);

        try {
            Files.createDirectories(FILE.getParent());
            Files.writeString(FILE, text, StandardCharsets.UTF_8);
        } catch (IOException e) {
            ZxmmMod.LOGGER.warn("[ZXMM] 写配置失败,下次启动还会用默认值: {}", e.toString());
        }
    }

    /** 读文本键。 */
    private static String text(Properties props, String key, String fallback) {
        String value = props.getProperty(key);
        return value == null || value.isBlank() ? fallback : value.trim();
    }

    /** 读整数键，读不出就给兜底值。 */
    private static int number(Properties props, String key, int fallback) {
        try {
            return Integer.parseInt(props.getProperty(key, String.valueOf(fallback)).trim());
        } catch (Exception e) {
            return fallback;
        }
    }

    /** 读长整数键，读不出就给兜底值(编号是 9 位，int 放得下但别跟着端口一起缩)。 */
    private static long longNumber(Properties props, String key, long fallback) {
        try {
            return Long.parseLong(props.getProperty(key, String.valueOf(fallback)).trim());
        } catch (Exception e) {
            return fallback;
        }
    }

    /** 读布尔键。 */
    private static boolean flag(Properties props, String key, boolean fallback) {
        String value = props.getProperty(key);
        return value == null || value.isBlank() ? fallback : Boolean.parseBoolean(value.trim());
    }

    /** 端口越界就用兜底值(0/负数会让 bind 直接失败)。 */
    private static int clamp(int value, int fallback) {
        return value >= 1 && value <= 65535 ? value : fallback;
    }
}
