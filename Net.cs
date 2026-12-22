using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Построчный протокол поверх TCP. Чтение идёт в фоновом потоке,
// отправка и обработка - в главном потоке Unity.
public class NetLink
{
    TcpClient client;
    StreamReader reader;
    StreamWriter writer;
    Thread thread;
    volatile bool running;

    public readonly ConcurrentQueue<string> Inbox = new ConcurrentQueue<string>();
    public bool Alive => running;

    public void Attach(TcpClient c)
    {
        client = c;
        client.NoDelay = true;
        var s = c.GetStream();
        reader = new StreamReader(s, Encoding.UTF8);
        writer = new StreamWriter(s, Encoding.UTF8) { AutoFlush = true };
        running = true;
        thread = new Thread(ReadLoop) { IsBackground = true };
        thread.Start();
    }

    void ReadLoop()
    {
        try
        {
            string line;
            while (running && (line = reader.ReadLine()) != null)
                Inbox.Enqueue(line);
        }
        catch { }
        running = false;
        Inbox.Enqueue("#closed");
    }

    public void Send(string msg)
    {
        if (!running || writer == null) return;
        try { writer.WriteLine(msg); }
        catch { running = false; }
    }

    public void Close()
    {
        running = false;
        try { client?.Close(); } catch { }
    }
}
