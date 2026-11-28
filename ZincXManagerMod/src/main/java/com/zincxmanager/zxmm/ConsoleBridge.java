package com.zincxmanager.zxmm;

import java.util.Collections;                             //导入Collections(newSetFromMap 造并发 Set)
import java.util.List;                                    //导入List(收集到的输出行)
import java.util.Set;                                     //导入Set(正在订阅持续输出的连接)
import java.util.concurrent.ConcurrentHashMap;            //导入ConcurrentHashMap(并发 Set 的底层 map)
import java.util.concurrent.CopyOnWriteArrayList;         //导入CopyOnWriteArrayList(日志线程来自各个线程)



import net.minecraft.server.MinecraftServer;              //导入MinecraftServer(执行命令/造命令源)
import net.neoforged.neoforge.server.ServerLifecycleHooks; //导入ServerLifecycleHooks(取当前服务器实例)

import org.apache.logging.log4j.LogManager;                              //导入LogManager(取 root logger)
import org.apache.logging.log4j.core.LogEvent;                           //导入LogEvent(一条日志记录)
import org.apache.logging.log4j.core.Logger;                             //导入Logger(core 版,能挂 appender)
import org.apache.logging.log4j.core.appender.AbstractAppender;          //导入AbstractAppender(自写 appender 的基类)
import org.apache.logging.log4j.core.config.Property;                    //导入Property(appender 的配置项,这里不用)

/**
 * 控制台桥接：替 ZXMS 执行一条服务器命令，把这段时间的日志当输出捞回来。
 *
 * <p>只做"执行 + 取输出"。命令能不能执行、要不要拦，全由 ZXMS 决定。</p>
 */
public final class ConsoleBridge {

    /** 一次执行的结局：成功时带输出，失败时带原因。 */
    public record Result(boolean ok, String text) {
    }

    /** 一次执行最多回多少字，超了截断（整段回给 ZXMS 的界面，太大会卡）。 */
    private static final int MAX_CHARS = 2000;

    /** 多行输出拼成一行用的分隔符：21200 是按行读的文本协议，结果里不能出现换行。 */
    private static final String LINE_JOIN = " ⏎ ";

    /** 执行互斥：两个命令同时跑会各挂一个 appender，输出互相串味。 */
    private static final Object RUN_LOCK = new Object();   //执行期间的锁

    /** 开关互斥：并发切 tap 时不能重复挂或漏摘 appender。 */
    private static final Object TAP_LOCK = new Object();   //tap 开关的锁

    /** 正在转发输出的常驻 appender；null = 没有任何连接在订阅。 */
    private static volatile AbstractAppender tapAppender;

    /**
     * 正在订阅持续输出的连接（直接用连接对象本身当 key）。
     *
     * <p>必须按连接记，不能一个全局开关：21200 正常只连一条 ZXMS，但令牌为空时本机任何进程都能连进来，
     * 全局开关会让这些来路不明的连接白拿全部控制台输出。appender 仍然只有一个，
     * 从 0 条订阅变 1 条时挂上、从 1 条变 0 条时摘掉，避免同一行日志被推两次。</p>
     */
    private static final Set<Object> TAPPED = Collections.newSetFromMap(new ConcurrentHashMap<Object, Boolean>());

    private ConsoleBridge() {
    }

    /**
     * 在服务器主线程执行一条命令，返回执行期间收集到的日志。
     *
     * @param command 命令（带不带开头的 '/' 都行）
     * @return 成功时带输出（多行用 ⏎ 拼成一行，最多 {@value #MAX_CHARS} 字）；解析不通过时 ok=false、text 是原因
     */
    public static Result run(String command) {
        MinecraftServer server = ServerLifecycleHooks.getCurrentServer();
        if (server == null) {
            throw new IllegalStateException("服务器还没起来");
        }

        // performPrefixedCommand 自己会把解析失败的异常吞掉改成一条日志,调用方分不出成败;
        // 所以先只解析一遍:解析不过就直接回错误,不执行
        String plain = command.startsWith("/") ? command.substring(1) : command;

        // 先打这一行再挂 appender，免得它自己进到输出里；[ZXMM] 前缀也会让 tap 跳过它
        ZxmmMod.LOGGER.info("[ZXMM] 按 ZXMS 指令执行控制台命令: {}", command);

        synchronized (RUN_LOCK) {
            try {
                var parse = server.getCommands().getDispatcher().parse(plain, server.createCommandSourceStack());

                // 这一版 Brigadier 的 parse 不抛异常,解析失败的表现是"没解析出节点"或"还有剩余没读"(
                // 比如「这不是命令」整段都是剩余),两种情况都得回 err,不能当成功
                if (parse.getContext().getNodes().isEmpty() || parse.getReader().canRead()) {
                    return new Result(false, "未知或不完整的命令: " + plain);
                }
            } catch (Exception e) {
                return new Result(false, e.getMessage() == null ? e.toString() : e.getMessage());
            }

            Logger root = rootLogger();
            CaptureAppender capture = new CaptureAppender("zxmm-console-capture-" + System.nanoTime());
            capture.start();

            root.addAppender(capture);
            try {
                server.getCommands().performPrefixedCommand(server.createCommandSourceStack(), command);
            } finally {
                root.removeAppender(capture);
                capture.stop();
            }

            return new Result(true, capture.joined());
        }
    }

    /**
     * 开 / 关某一条连接上的持续输出：开着时服务器每写一行日志就推一条 {@code evt|console|行} 给这条连接。
     *
     * <p>订阅集合 {@link #TAPPED} 和 {@link #tapAppender} 都在同一把锁里改，所以同一条连接重复"开"直接返回，
     * 不会把同一个 appender 挂两遍 —— 否则每行输出会推两条给 ZXMS。最后一条连接关掉时才摘 appender。</p>
     *
     * @param link 订阅的连接（ZXMS 那条 21200 连接对象；null 直接忽略，绝不退化成群发）
     * @param on   true = 开，false = 关（重复开不叠加，关的时候本来没开也不报错）
     */
    public static void tap(Object link, boolean on) {
        if (link == null) {
            return;
        }

        synchronized (TAP_LOCK) {
            if (!on) {
                if (!TAPPED.remove(link)) {
                    return;
                }

                if (!TAPPED.isEmpty()) {
                    ZxmmMod.LOGGER.info("[ZXMM] 持续控制台输出已关闭（这条连接），仍有 {} 条连接在看", TAPPED.size());
                    return;
                }

                AbstractAppender current = tapAppender;
                tapAppender = null;
                if (current != null) {
                    rootLogger().removeAppender(current);
                    current.stop();
                }
                ZxmmMod.LOGGER.info("[ZXMM] 持续控制台输出已关闭");
                return;
            }

            if (!TAPPED.add(link)) {
                return;   //这条连接已经在看，再挂一个就会把同一行推两遍
            }

            if (tapAppender != null) {
                ZxmmMod.LOGGER.info("[ZXMM] 持续控制台输出已开启（第 {} 条连接）", TAPPED.size());
                return;
            }

            AbstractAppender appender = new TapAppender("zxmm-console-tap");
            appender.start();
            rootLogger().addAppender(appender);
            tapAppender = appender;
            ZxmmMod.LOGGER.info("[ZXMM] 持续控制台输出已开启");
        }
    }

    /** 取 log4j2 的 root logger：MC 自己打的日志最终都汇到这一个上。 */
    private static Logger rootLogger() {
        return (Logger) LogManager.getLogger(LogManager.ROOT_LOGGER_NAME);
    }

    /**
     * 把一条日志压成一行。
     *
     * <p>两件事：消息里可能自带换行，会打断 21200 的行协议；而 {@code |} 是这条协议的段分隔符，
     * ZXMS 解析 {@code res|id|ok|结果} 时只取第一个 {@code |} 之后那一段，日志里再出现竖线，
     * 后面的内容在 ZXMS 界面上就整段没了（MC 的表格输出、带符号的玩家昵称都会踩到）。
     * 所以竖线换成看得见的全角斜杠，宁可显示成 ／ 也不丢内容。</p>
     */
    private static String oneLine(String text) {
        return text.replace('\r', ' ').replace('\n', ' ').replace('|', '／');
    }

    /** 执行期间临时挂上去的输出收集器。 */
    private static final class CaptureAppender extends AbstractAppender {

        /** 收集到的行（日志可能从任意线程来）。 */
        private final List<String> lines = new CopyOnWriteArrayList<>();

        private CaptureAppender(String name) {
            super(name, null, null, true, Property.EMPTY_ARRAY);
        }

        @Override
        public void append(LogEvent event) {
            lines.add(oneLine(event.getMessage().getFormattedMessage()));
        }

        /** 拼成一行回给 ZXMS；超长截断并标出原来有多少字。 */
        private String joined() {
            String text = String.join(LINE_JOIN, lines);
            if (text.length() <= MAX_CHARS) {
                return text;
            }

            return text.substring(0, MAX_CHARS) + "…(共 " + text.length() + " 字)";
        }
    }

    /** 常驻的输出现场转发器。 */
    private static final class TapAppender extends AbstractAppender {

        private TapAppender(String name) {
            super(name, null, null, true, Property.EMPTY_ARRAY);
        }

        @Override
        public void append(LogEvent event) {
            String text = oneLine(event.getMessage().getFormattedMessage());

            // ZXMM 自己打的日志再推给 ZXMS，会绕成 deliver → 日志 → deliver 自己喂自己
            if (text.contains("[ZXMM]")) {
                return;
            }

            // 只推给订阅过的那几条连接：184 行这里原来是群发，谁连上 21200 谁就能拿到全部控制台输出。
            // 遍历的是并发 Set，deliverTo 写失败时会把连接摘掉，遍历本身不会抛 ConcurrentModificationException。
            for (Object link : TAPPED) {
                ZxmmApi.deliverTo(link, "evt|console|" + text);
            }
        }
    }
}
