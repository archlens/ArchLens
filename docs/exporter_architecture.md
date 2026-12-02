```mermaid
---
config:
  theme: redux
---
classDiagram
    Exporter <|.. json.Exporter
    Exporter <|.. mermaid.Exporter
    Exporter <|.. html.Exporter
    html.Exporter *-- html.inner
    class Exporter{
      <<interface>>
      +Extension() string
      +ExportGraph(*Graph, string, string) []byte
      +ExportDiff(*Diff, string, string) []byte
    }
    class json.Exporter{
      -string rootFolder
    }
    class mermaid.Exporter{
      -bool markdown
      -wrap(string) []byte
      -labels([]string, string) map[string]string
    }
    class html.Exporter{
      -inner inner
      -bool live
      -wrap(string, []byte) []byte
    }
    class html.inner{
      <<interface>>
      +ExportGraph(*Graph, string, string) []byte
      +ExportDiff(*Diff, string, string) []byte
    }
```