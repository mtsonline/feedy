// Feedy RSS Reader - OPML-Import und -Export der Feed-Liste
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;

namespace Feedy
{
    public sealed class OpmlImportResult
    {
        public int Added;
        public int SkippedExisting;
        public int SkippedInvalid;
    }

    public static class Opml
    {
        public static void Export(Config cfg, string path)
        {
            XmlWriterSettings ws = new XmlWriterSettings();
            ws.Indent = true;
            ws.Encoding = new UTF8Encoding(false);
            using (XmlWriter w = XmlWriter.Create(path, ws))
            {
                w.WriteStartDocument();
                w.WriteStartElement("opml");
                w.WriteAttributeString("version", "2.0");
                w.WriteStartElement("head");
                w.WriteElementString("title", "Feedy Feeds");
                w.WriteEndElement();
                w.WriteStartElement("body");
                List<string> ids = new List<string>(cfg.Feeds.Keys);
                ids.Sort(StringComparer.Ordinal);
                foreach (string id in ids)
                {
                    FeedDef f = cfg.Feeds[id];
                    w.WriteStartElement("outline");
                    w.WriteAttributeString("type", "rss");
                    w.WriteAttributeString("text", f.Name);
                    w.WriteAttributeString("title", f.Name);
                    w.WriteAttributeString("xmlUrl", f.Url);
                    w.WriteAttributeString("feedyId", id);
                    w.WriteEndElement();
                }
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndDocument();
            }
        }

        /// <summary>Liest eine OPML-Datei und ergänzt neue Feeds (bereits vorhandene Adressen werden übersprungen).</summary>
        public static OpmlImportResult Import(Config cfg, string path)
        {
            OpmlImportResult r = new OpmlImportResult();
            XmlDocument doc = new XmlDocument();
            doc.XmlResolver = null;
            using (XmlReader reader = XmlReader.Create(new MemoryStream(File.ReadAllBytes(path)), FeedParser.SafeXmlSettings()))
            {
                doc.Load(reader);
            }
            HashSet<string> urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FeedDef f in cfg.Feeds.Values) urls.Add(f.Url.Trim());
            XmlNodeList outlines = doc.GetElementsByTagName("outline");
            foreach (XmlNode n in outlines)
            {
                XmlAttribute urlAttr = n.Attributes != null ? n.Attributes["xmlUrl"] : null;
                if (urlAttr == null) continue; // Ordner
                Uri u = Urls.ParseHttp(urlAttr.Value);
                if (u == null) { r.SkippedInvalid++; continue; }
                string url = urlAttr.Value.Trim();
                if (!urls.Add(url)) { r.SkippedExisting++; continue; }
                string name = Attr(n, "title");
                if (name.Length == 0) name = Attr(n, "text");
                if (name.Length == 0) name = u.Host;
                string id = Attr(n, "feedyId");
                if (!Config.IsValidFeedId(id) || cfg.Feeds.ContainsKey(id)) id = cfg.NextFreeFeedId();
                cfg.Feeds[id] = new FeedDef(name, url);
                r.Added++;
            }
            return r;
        }

        private static string Attr(XmlNode n, string name)
        {
            XmlAttribute a = n.Attributes != null ? n.Attributes[name] : null;
            return a != null ? a.Value.Trim() : "";
        }
    }
}
