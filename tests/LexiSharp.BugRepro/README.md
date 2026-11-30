# LexiSharp.BugRepro

Tests de reproduction des bugs documentés dans [`BUGS.md`](../../BUGS.md).

Ce projet exprime le comportement attendu des bugs documentés. Il est **volontairement rouge pour les bugs non corrigés**; les quatre tests automatisables du top 5 passent après leur correction. Il n’est pas ajouté à `LexiSharp.slnx` pour ne pas casser la suite principale.

```bash
cd /tmp/opencode
dotnet test /home/manu/sources/LexiSharp/tests/LexiSharp.BugRepro/LexiSharp.BugRepro.csproj
```

Le chemin absolu suppose que le checkout reste dans `/home/manu/sources/LexiSharp`. Depuis un autre environnement, utiliser le chemin du projet et un SDK compatible avec `global.json`.

Les tests référencent les assemblies Release déjà construites du dépôt. Reconstruire la solution avant une nouvelle campagne si les sources changent.

La matrice complète (reproduit / partiellement reproduit / non reproduit) est dans `BUGS.md`.
