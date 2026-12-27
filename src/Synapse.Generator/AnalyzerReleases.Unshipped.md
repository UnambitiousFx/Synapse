; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SYN101 | Synapse.Analyzers | Warning | RequestWithoutHandlerAnalyzer
SYN102 | Synapse.Analyzers | Warning | BehaviorWithoutHandlersAnalyzer
SYN103 | Synapse.Analyzers | Warning | HandlerAttributeOnRecordAnalyzer
SYN104 | Synapse.Analyzers | Warning | UnattributedHandlerAnalyzer
SYN105 | Synapse.Analyzers | Warning | GlobalBehaviorRegisterGroupAnalyzer
MDG018 | Synapse.Generator | Error | BehaviorOrderingAnalysis
MDG019 | Synapse.Generator | Error | BehaviorOrderingAnalysis
MDG020 | Synapse.Generator | Error | EventNameAnalysis
