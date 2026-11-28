package com.zincxmanager.zxmm;

import java.io.IOException;                                 //导入IOException(读写失败交给上层转 err|)
import java.nio.charset.StandardCharsets;                   //导入StandardCharsets(UTF_8)
import java.nio.file.AtomicMoveNotSupportedException;       //导入AtomicMoveNotSupportedException(个别盘不支持原子换名)
import java.nio.file.Files;                                 //导入Files(读/写/建目录/换名)
import java.nio.file.InvalidPathException;                  //导入InvalidPathException(路径里有非法字符)
import java.nio.file.Path;                                  //导入Path(目标文件路径)
import java.nio.file.StandardCopyOption;                    //导入StandardCopyOption(REPLACE_EXISTING/ATOMIC_MOVE)
import java.util.ArrayList;                                 //导入ArrayList(文件行)
import java.util.List;                                      //导入List(文件行接口)
import java.util.Locale;                                    //导入Locale(扩展名统一小写)

/**
 * 改服务器目录下一个配置文件里的一个键：键存在就改值，不存在就追加到末尾。
 *
 * <p>ZXMS 通过 {@code config} 命令调它，用来远程调 server.properties、模组 .toml 这类参数。
 * 这里只做两件事：把路径钉在服务器目录里（安全边界），然后改一行。
 * 哪些文件算配置、值合不合法，全在 ZXMS 那边决定。</p>
 */
public final class ConfigFileWriter {

    private ConfigFileWriter() {
    }

    /**
     * 把 {@code relativeFile} 里的 {@code key} 改成 {@code value}，注释和行序原样保留。
     *
     * @param serverDirectory 服务器工作目录({@code MinecraftServer#getServerDirectory()})，所有写入都限制在这棵子树里
     * @param relativeFile    相对服务器目录的文件路径，如 {@code server.properties}、{@code config/x.toml}
     * @param key             键名，前后空白忽略
     * @param value           新值(空串 = 把这个键的值清空)
     * @return 改之前的值；原来没有这个键返回空串
     * @throws IOException 路径越界或读写失败(上层转成 {@code err|})
     */
    public static String set(Path serverDirectory, String relativeFile, String key, String value) throws IOException {
        String wantedKey = key == null ? "" : key.trim();                //要找的键名
        String newValue = value == null ? "" : value;                    //写入的新值(可能为空)

        if (wantedKey.isEmpty()) {
            throw new IOException("键名不能为空");
        }

        Path target = resolveInside(serverDirectory, relativeFile);       //已确认落在服务器目录内的目标文件
        String name = String.valueOf(target.getFileName());               //文件名(定扩展名用)
        Path parent = target.getParent();                                 //父目录，不存在要建
        if (parent != null) {
            Files.createDirectories(parent);
        }

        String raw = Files.exists(target) ? Files.readString(target, StandardCharsets.UTF_8) : "";

        // 按原文件的换行风格写回：CRLF 的文件改完仍然是 CRLF，不制造整文件 diff
        String eol = raw.contains("\r\n") ? "\r\n" : "\n";

        List<String> lines = new ArrayList<>();
        if (!raw.isEmpty()) {
            lines.addAll(List.of(raw.split("\r?\n", -1)));
            if (lines.get(lines.size() - 1).isEmpty()) {
                lines.remove(lines.size() - 1);   //split 末尾多出来的空串只是文件的结尾换行
            }
        }

        String previous = "";   //改之前的值
        boolean found = false;

        for (int i = 0; i < lines.size(); i++) {
            String line = lines.get(i);
            int separator = separatorIndex(line);

            if (separator < 0 || !line.substring(0, separator).trim().equals(wantedKey)) {
                continue;   //注释、空行、别的键都原样留着
            }

            int valueStart = separator + 1;
            while (valueStart < line.length()
                    && (line.charAt(valueStart) == ' ' || line.charAt(valueStart) == '\t')) {
                valueStart++;   //跳过 '=' / ':' 后面的空白，只留下前缀写法
            }

            int commentAt = commentIndex(line, valueStart);
            if (commentAt > valueStart) {
                // 注释前面那串空格算注释、不算值：换完值 "a=b # 说明" 的空格才不丢
                while (commentAt > valueStart
                        && (line.charAt(commentAt - 1) == ' ' || line.charAt(commentAt - 1) == '\t')) {
                    commentAt--;
                }
            }

            previous = line.substring(valueStart, commentAt < 0 ? line.length() : commentAt).trim();
            String comment = commentAt < 0 ? "" : line.substring(commentAt);

            lines.set(i, line.substring(0, valueStart) + newValue + comment);
            found = true;
            break;   //同名键只改第一次出现的那个
        }

        if (!found) {
            lines.add(wantedKey + separatorFor(name, lines) + newValue);
        }

        String content = String.join(eol, lines) + eol;
        atomicWrite(target, parent, content);

        return previous;
    }

    /**
     * 把文件参数解析成服务器目录内的绝对路径，越界一律拒绝。
     *
     * <p>这是安全边界：21200 上能下发命令的一方就能改服务器配置文件，
     * 一旦放开绝对路径或 {@code ..}，一条 {@code config|../../Windows/win.ini|…} 就写穿到服务器目录之外，
     * 所以这里宁可直接报错也不猜用户想写到哪。哪些文件算配置、能不能改，仍然由 ZXMS 决定。</p>
     *
     * @param serverDirectory 服务器工作目录
     * @param relativeFile    请求里给的文件路径(相对路径)
     * @return 规范化后的目标文件路径
     * @throws IOException 路径为空、绝对路径、含 {@code ..}、或经链接跑到目录外
     */
    static Path resolveInside(Path serverDirectory, String relativeFile) throws IOException {
        if (serverDirectory == null) {
            throw new IOException("服务器目录未知");
        }

        String raw = relativeFile == null ? "" : relativeFile.trim();   //请求里的原始文件参数
        if (raw.isEmpty()) {
            throw new IOException("文件路径是空的");
        }

        // ZXMS 发参数时把 '|' 换成了 '/'，但人手工发 '\' 也要认，统一成 '/' 再逐段检查
        String unified = raw.replace('\\', '/');   //统一分隔符后的路径

        if (unified.startsWith("/") || unified.startsWith("//") || unified.matches("^[A-Za-z]:.*")) {
            throw new IOException("只接受服务器目录下的相对路径: " + raw);
        }

        for (String segment : unified.split("/")) {
            if ("..".equals(segment)) {
                throw new IOException("路径里不允许出现 ..: " + raw);
            }
        }

        Path root = serverDirectory.toAbsolutePath().normalize();   //服务器目录(判越界的基准)
        Path target;
        try {
            target = root.resolve(unified).normalize();
        } catch (InvalidPathException e) {
            throw new IOException("路径不合法: " + raw, e);
        }

        if (!target.startsWith(root) || target.equals(root) || target.getFileName() == null) {
            throw new IOException("路径跑出服务器目录了: " + raw);
        }

        // 已存在的目录联接/软链接可能指到外面，按真实路径再核一次
        if (Files.exists(target)) {
            Path real = target.toRealPath();   //链接展开后的真实路径
            if (!real.startsWith(root.toRealPath())) {
                throw new IOException("路径经链接跑出服务器目录了: " + raw);
            }
        }

        return target;
    }

    /**
     * 找出这一行键值分隔符的位置：第一个 {@code =} 或 {@code :}。
     *
     * <p>只取第一个，值里的 {@code =} / {@code :} 才不会被截断（比如日志格式、JDBC 串）。</p>
     *
     * @return 分隔符下标；注释、空行、{@code [节名]} 这类没有键值的行返回 -1
     */
    private static int separatorIndex(String line) {
        String trimmed = line.trim();
        if (trimmed.isEmpty() || trimmed.startsWith("#") || trimmed.startsWith("!") || trimmed.startsWith(";")) {
            return -1;
        }

        int equal = line.indexOf('=');
        int colon = line.indexOf(':');
        if (equal < 0) {
            return colon;
        }
        if (colon < 0) {
            return equal;
        }

        return Math.min(equal, colon);   //谁先出现谁就是分隔符
    }

    /**
     * 找行尾注释的起点，别把 {@code key = 1 # 说明} 里的注释当成值改掉。
     *
     * @param line 整行
     * @param from 值开始的位置
     * @return {@code #} 的下标；没有行尾注释返回 -1
     */
    private static int commentIndex(String line, int from) {
        char quote = 0;   //当前在哪种引号里，0 表示不在引号里

        for (int i = from; i < line.length(); i++) {
            char c = line.charAt(i);

            if (quote != 0) {
                if (c == quote) {
                    quote = 0;
                }
                continue;
            }

            if (c == '"' || c == '\'') {
                quote = c;
                continue;
            }

            if (c == '#' && (i == from || line.charAt(i - 1) == ' ' || line.charAt(i - 1) == '\t')) {
                return i;
            }
        }

        return -1;
    }

    /**
     * 追加新键时用哪种分隔符：{@code .properties} 一律 {@code =}；其它按文件里占多数的那种。
     *
     * @param fileName 文件名，用来定扩展名
     * @param lines    文件现有内容(空文件按扩展名猜)
     * @return 拼在键名后面的分隔符
     */
    private static String separatorFor(String fileName, List<String> lines) {
        String lower = fileName.toLowerCase(Locale.ROOT);
        if (lower.endsWith(".properties")) {
            return "=";
        }

        int equal = 0;
        int colon = 0;
        for (String line : lines) {
            int separator = separatorIndex(line);
            if (separator < 0) {
                continue;
            }
            if (line.charAt(separator) == '=') {
                equal++;
            } else {
                colon++;
            }
        }

        if (equal == 0 && colon == 0) {
            // TOML 用 '='，YAML 用 ':'，空文件只能按扩展名猜
            return lower.endsWith(".yml") || lower.endsWith(".yaml") ? ": " : "=";
        }

        return colon > equal ? ": " : "=";
    }

    /**
     * 先写同目录临时文件再换名，避免写一半断电/崩溃把服端配置写坏。
     *
     * @param target 目标文件
     * @param parent 目标所在目录(临时文件必须同目录，跨盘换名不原子)
     * @param content 完整的新内容
     * @throws IOException 写或换名失败
     */
    private static void atomicWrite(Path target, Path parent, String content) throws IOException {
        Path directory = parent == null ? Path.of(".") : parent;
        Path plainName = target.getFileName();                              //只要文件名：临时文件名前缀里不许带分隔符
        String base = plainName == null ? "config" : plainName.toString();
        Path temp = Files.createTempFile(directory, "." + base + "-", ".tmp");   //同目录临时文件

        try {
            Files.writeString(temp, content, StandardCharsets.UTF_8);

            try {
                Files.move(temp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
            } catch (AtomicMoveNotSupportedException e) {
                // 网络盘 / 部分 FAT 不支持原子换名，退化成普通替换(至少内容已经写全了)
                Files.move(temp, target, StandardCopyOption.REPLACE_EXISTING);
            }
        } finally {
            Files.deleteIfExists(temp);   //换名成功后这里已经没有文件
        }
    }
}
