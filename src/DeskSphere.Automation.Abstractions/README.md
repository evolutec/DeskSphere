# DeskSphere.Automation.Abstractions

Contrat public des automatisations DeskSphere : `AutomationRule`, `TriggerType`,
`ActionType`, `ScheduleEntry` et le validateur de sécurité `AutomationValidator`
(incl. garde SSRF des webhooks et approbation PowerShell par hash SHA-256).

Les plugins et scripts externes dépendent de ce paquet pour rester couplés au
contrat, sans tirer toute l'implémentation DeskSphere (Core/Windows/App).
