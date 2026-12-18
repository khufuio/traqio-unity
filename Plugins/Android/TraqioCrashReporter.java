package app.traqio.unity;

import android.content.Context;
import android.os.Build;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.IdentityHashMap;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Native crash capture for the Unity player on Android (HQ cmxs8rtu), opt-in
 * ({@code TraqioSdk.Init(…, captureCrashes: true)}). A Java port of the native Android
 * SDK's {@code CrashReporter.kt} (packages/sdk-android — keep them in step): plain Java so a
 * game needs no Kotlin runtime.
 *
 * <p>{@code Thread.setDefaultUncaughtExceptionHandler}, CHAINED: at crash time a minimal
 * report is written to disk — the exception's class, the method it was thrown from, the
 * frames of it and its causes, never a MESSAGE (it can carry app data) — then the handler
 * that was installed before ours runs (Unity's, Android's own, another crash SDK). The next
 * launch reads it back and deletes it ({@link #takePending}); the Unity SDK sends it as
 * {@code $error} with {@code kind: "native_crash"}.
 *
 * <p>Not covered: a native (NDK) signal in libunity / libil2cpp — that needs a signal
 * handler in a .so, which this package does not ship.
 */
public final class TraqioCrashReporter {
  public static final String FILE_NAME = "traqio-crash.report";
  private static final String DIRECTORY = "traqio-unity";
  private static final int MAX_FRAMES = 64;

  private static final AtomicBoolean installed = new AtomicBoolean(false);
  private static volatile File reportFile;
  private static volatile String headerText = "";

  private TraqioCrashReporter() {}

  /**
   * What groups a crash: the exception's class and the method it was thrown from —
   * {@code java.lang.IllegalStateException at com.app.Cart.total}. No message, and no file
   * or line: R8 names the file per build and lines move. The stack keeps them.
   */
  public static String nameOf(Throwable e) {
    StackTraceElement[] trace = e.getStackTrace();
    if (trace != null && trace.length > 0) {
      return e.getClass().getName() + " at " + trace[0].getClassName() + "." + trace[0].getMethodName();
    }
    return e.getClass().getName();
  }

  /** The report text: name, instant, header, then the frames — of the cause chain too, by class only. */
  public static String report(Throwable e, long nowMs, String header) {
    StringBuilder sb = new StringBuilder();
    sb.append("type=exception\n");
    sb.append("name=").append(nameOf(e).replace('\n', ' ')).append('\n');
    sb.append("ts=").append(nowMs).append('\n');
    sb.append(header);
    int frames = 0;
    Throwable current = e;
    IdentityHashMap<Throwable, Boolean> seen = new IdentityHashMap<>();
    while (current != null && frames < MAX_FRAMES && seen.put(current, Boolean.TRUE) == null) {
      if (current != e) {
        sb.append("frame=Caused by: ").append(current.getClass().getName()).append('\n');
        frames++;
      }
      for (StackTraceElement el : current.getStackTrace()) {
        if (frames >= MAX_FRAMES) break;
        sb.append("frame=at ").append(el.toString().replace('\n', ' ')).append('\n');
        frames++;
      }
      current = current.getCause();
    }
    return sb.toString();
  }

  /** The handler in front of {@code previous}: write, then hand the crash on — always. */
  static final class Handler implements Thread.UncaughtExceptionHandler {
    private final Thread.UncaughtExceptionHandler previous;

    Handler(Thread.UncaughtExceptionHandler previous) {
      this.previous = previous;
    }

    @Override
    public void uncaughtException(Thread t, Throwable e) {
      try {
        File f = reportFile;
        if (f != null) write(f, report(e, System.currentTimeMillis(), headerText));
      } catch (Throwable ignored) {
        // Reporting must never hide the crash.
      }
      if (previous != null) {
        previous.uncaughtException(t, e);
      } else if (t.getThreadGroup() != null) {
        // What the JVM does with no default handler.
        t.getThreadGroup().uncaughtException(t, e);
      }
    }
  }

  /**
   * Install the handler once per process, in front of the current default one. A later call
   * only refreshes the header. {@code unityHeader} = the platform / app version / build lines
   * the Unity side built; the OS version is added here. Never throws.
   */
  public static boolean install(Context context, String unityHeader) {
    try {
      File dir = new File(context.getFilesDir(), DIRECTORY);
      //noinspection ResultOfMethodCallIgnored
      dir.mkdirs();
      reportFile = new File(dir, FILE_NAME);
      String header = unityHeader == null ? "" : unityHeader;
      if (Build.VERSION.RELEASE != null) header += "osVersion=" + Build.VERSION.RELEASE.replace('\n', ' ') + "\n";
      headerText = header;
      if (!installed.compareAndSet(false, true)) return true;
      Thread.setDefaultUncaughtExceptionHandler(new Handler(Thread.getDefaultUncaughtExceptionHandler()));
      return true;
    } catch (Throwable t) {
      return false;
    }
  }

  /** The report an earlier run left, removed from disk as it is read — null when none. */
  public static String takePending(Context context) {
    try {
      File f = new File(new File(context.getFilesDir(), DIRECTORY), FILE_NAME);
      if (!f.exists()) return null;
      String text = null;
      try {
        text = read(f);
      } catch (IOException ignored) {
        // Unreadable: dropped below all the same.
      }
      //noinspection ResultOfMethodCallIgnored
      f.delete();
      return text == null || text.isEmpty() ? null : text;
    } catch (Throwable t) {
      return null;
    }
  }

  private static void write(File f, String text) throws IOException {
    try (OutputStream out = new FileOutputStream(f, false)) {
      out.write(text.getBytes(StandardCharsets.UTF_8));
    }
  }

  private static String read(File f) throws IOException {
    try (InputStream in = new FileInputStream(f)) {
      byte[] buf = new byte[(int) Math.min(f.length(), 256 * 1024)];
      int off = 0;
      while (off < buf.length) {
        int n = in.read(buf, off, buf.length - off);
        if (n < 0) break;
        off += n;
      }
      return new String(buf, 0, off, StandardCharsets.UTF_8);
    }
  }
}
