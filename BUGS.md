# Rapport de bugs — LexiSharp

- **Date :** 2026-11-29
- **Commit revu :** `ea65a4b` (`v1.3.0`)
- **Périmètre :** `src/`, `tests/`, `bench/`, `samples/`, workflows, scripts et documentation.
- **Statut :** **top 5 corrigé sur `main`**, 57 problèmes restent documentés.
- **Nombre de problèmes groupés :** **62** (3 P0, 19 P1, 34 P2, 6 P3).
- **Reproduction automatisée avant correction :** **44 bugs reproduits complètement**, **1 partiellement reproduit**, **17 non reproduits par test automatisé** (détail ci-dessous).

## Top 5 par impact

| Rang | Bug | Conséquence concrète | Reproduction |
|---:|---|---|---|
| **1** | **P0-01 — Cache d’index appliqué au mauvais corpus** | Un run peut afficher `nDCG=1.000` alors que le corpus courant ne contient plus aucun terme de la requête. Les chiffres publiés, les réglages et les décisions de release peuvent donc reposer silencieusement sur les données d’un autre corpus. | **Corrigé**; tests cache verts |
| **2** | **P0-02 — Gate de pins vide déclarée verte** | La CI peut afficher « every pinned configuration reproduced » sans rejouer une seule configuration. Une régression du tokenizer, du scorer ou des métriques peut passer inaperçue. | **Corrigé**; test pins vert |
| **3** | **P1-11 — Réindexation PostgreSQL sparse non atomique** | `TRUNCATE` détruit l’ancien corpus avant les nouveaux embeddings/inserts. En cas d’erreur, la base reste vide ou partiellement remplie; avec `MaxPoolSize=1`, l’opération peut aussi attendre une connexion qu’elle retient elle-même. | **Corrigé**; tests d’intégration ajoutés, non exécutés localement |
| **4** | **P0-03 — Qrel de grade `0` transformé en pertinent** | Un document explicitement non pertinent devient pertinent. Sur le cas reproduit, nDCG, MAP, MRR et rappel passent artificiellement à `1.0000`, faussant directement l’évaluation de la qualité. | **Corrigé**; test qrels vert |
| **5** | **P1-01 — Postings perdus après mutation d’un store segmenté** | Après remplacement ou suppression, un document peut rester dans `Count`/`GetTerms` mais disparaître des postings, des candidats et des résultats. Les statistiques et le classement deviennent silencieusement incohérents. | **Corrigé**; test overlay vert |

Les cinq bugs suivants par impact sont **P1-12** (corruption du `tsv` partagé), **P1-13** (requête ParadeDB sans limite mémoire), **P1-02** (document exclu qui revient), **P1-07** (crash KNN après suppressions) et **P1-08** (perte d’exemples lors du retrain en ligne).

### Correctifs appliqués sur `main`

- **P0-01** : empreinte SHA-256 du contenu du corpus, version/dataset du cache validés, rebuild automatique si l’empreinte change.
- **P0-02** : un fichier de pins sans regression pin ou sans index fingerprint est refusé.
- **P1-11** : `TRUNCATE` et insertions partagent une seule connexion/transaction; rollback en cas d’échec.
- **P0-03** : un grade `0` reste non pertinent et est exclu des vues binaires/gradées.
- **P1-01** : l’état `LastOrdinal` de l’overlay est réinitialisé après retrait d’un posting.

Validation locale : tests ciblés verts, suite principale **3 309 réussis / 190 ignorés**, golden master et API docs inchangés. Les deux tests PostgreSQL ajoutés sont ignorés localement faute de serveur.

## Priorités

- **P0** : peut publier silencieusement de mauvaises métriques ou faire passer une gate sans contrôle.
- **P1** : crash, perte/corruption de données, fuite de documents ou violation majeure d’un contrat.
- **P2** : résultat incorrect sur un cas réel mais plus étroit, score invalide, ressource ou outil défaillant.
- **P3** : diagnostic, documentation, CI ou hygiène d’exécution.

## Statut de reproduction automatisée

Les tests de reproduction sont dans `tests/LexiSharp.BugRepro/`, volontairement **hors de la solution principale**. Ils étaient rouges avant les correctifs du top 5; les quatre tests automatisables de ce top 5 passent maintenant.

Commande utilisée depuis `/tmp/opencode` (le SDK épinglé par le dépôt n’est pas installé sur cette machine) :

```bash
dotnet test /home/manu/sources/LexiSharp/tests/LexiSharp.BugRepro/LexiSharp.BugRepro.csproj
```

Résultat après correction du top 5 : **48 tests, 44 échecs, 4 réussites, 0 ignoré**. Les 44 échecs restants correspondent aux bugs non corrigés; les quatre réussites confirment les correctifs P0-01, P0-02, P0-03 et P1-01.

### Bugs reproduits complètement avant correction

| IDs | Tests |
|---|---|
| P0-01, P0-02, P0-03 | `P0Tests` |
| P1-01 à P1-10 | `P1CoreTests` (P1-05 a deux tests : cache plat et `Clear`) |
| P1-15, P1-17, P1-19 | `P1DemoAndCliTests` (P1-19 a trois tests : CLI, Eval, chemin unsafe) |
| CORE-007 à CORE-018 | `P2CoreTests` |
| ML-005 à ML-013 | `P2ClassificationTests` |
| PG-005, PG-006, PG-008, PG-009, PG-010 | `P2IntegrationTests` |
| CLI-012 | `P2HarnessTests` |
| PG-011 | `P3Tests` |

### Bug partiellement reproduit

| ID | Statut précis |
|---|---|
| PG-007 | **Partiellement reproduit** : le test `PG_007_OnnxSignatureMustNotCollideOnPrefixes` échoue sur la collision de préfixes. L’omission de `OutputName` dans la signature reste validée uniquement par analyse statique, faute de modèle ONNX à deux sorties dans les fixtures. |

### Bugs non reproduits par test automatisé

| ID | Raison de l’absence de test fiable |
|---|---|
| P1-11 | **Corrigé**; deux tests d’intégration ont été ajoutés mais restent ignorés localement faute de serveur PostgreSQL. |
| P1-12 | Nécessite un vrai PostgreSQL pour observer la corruption du `tsv`/`text_fields`. |
| P1-13 | Nécessite un vrai PostgreSQL/ParadeDB et un corpus large pour observer la limite absente. |
| P1-14 | `DemoCorpusSet` ne porte pas de qrels; écrire un test supposerait de choisir une vérité externe au contrat actuel. |
| P1-16 | Le test nécessite le harness d’évaluation complet et un corpus/qrels; la violation d’en-tête est constatée par code. |
| P1-18 | Le comportement attendu en cas de version invalide n’est pas spécifié (refus ou rebuild); aucun test honnête ne peut trancher sans figer ce contrat. |
| PG-004 | Nécessite un vrai PostgreSQL avec une colonne `ContentField` personnalisée. |
| CLI-010 | Le service n’expose pas de contrat de fermeture; un test de répertoires temp serait dépendant du système et de l’ordonnancement. |
| CLI-011 | Automatisable avec une assembly fixture dédiée, mais aucun test fiable n’a encore été écrit. |
| CLI-013 | Le lane de quantification dépend d’un pool de vecteurs réel ou d’un fixture lourd absent du projet de reproduction. |
| CLI-014 | Le test laisserait des répertoires système et dépendrait de l’état du `/tmp` de la machine. |
| CLI-015 | La reproduction nécessite le modèle SPLADE et ses tokenizers, non disponibles dans le projet de reproduction. |
| DOC-001 | Vérification de liens HTTP publiés, pas un test unitaire hermétique. |
| CI-001 | Simulation de l’API GitHub Actions et des check-runs, hors suite .NET. |
| CI-002 | Comportement du cache GitHub Actions, hors suite .NET. |
| SCRIPT-001 | Reproduction shell manuelle effectuée; pas de test xUnit dédié. |
| SCRIPT-002 | Validation de métadonnées de fixtures Python, hors suite .NET. |

---

## P0 — Bugs critiques

### P0-01 — Le cache d’index ignore `--data` et peut réutiliser un autre corpus

**Statut : corrigé sur `main`.**

**Emplacement :** `bench/LexiSharp.Eval/IndexCache.cs:192-210`

`CorpusStamp()` retrouve le fichier du corpus sous `AppContext.BaseDirectory`, et non dans le répertoire `--data` réellement chargé. Si le fichier attendu n’existe pas, l’empreinte se réduit au nombre de documents.

**Reproduction exécutée :**

1. Corpus `nfcorpus` personnalisé : `d1 = "alpha beta"`, requête `q1 = "alpha"`.
2. Premier run avec `--index-cache` : nDCG `1.000`.
3. Remplacer le texte par `"gamma delta"`, sans changer le nombre de documents ni le nombre de termes.
4. Relancer avec le même cache, puis sans cache.

**Sorties :**

```text
Premier run : Index built and cached ... BM25 nDCG = 1.000
Second run  : Index loaded from cache ... BM25 nDCG = 1.000
Contrôle     : corpus reconstruit ... BM25 nDCG = 0.000
```

**Impact :** les métriques sont calculées sur un ancien corpus sans aucun avertissement.

**Correctif suggéré :** conserver le chemin source dans `BeirCorpus` (ou passer `dataBaseDir` au cache), valider ce chemin et préférer une empreinte de contenu. Refuser un cache dont l’origine ne peut pas être établie.

### P0-02 — Un fichier de pins vide ou incomplet fait passer la gate

**Statut : corrigé sur `main`.**

**Emplacements :** `bench/LexiSharp.Eval/PinnedReference.cs:92-102`, `bench/LexiSharp.Eval/ReferenceVerifier.cs:136-150`

Les tableaux absents deviennent `[]`, puis `regressions.All(...)` et `fingerprints.All(...)` renvoient `true`.

**Reproduction exécutée :** `--verify-reference` avec :

```json
{"schemaVersion":1}
```

**Sortie :**

```text
OK: every pinned configuration reproduced, and every index matches its reference.
```

Code de sortie : `0`, alors qu’aucune configuration n’a été rejouée.

**Impact :** une gate CI peut être verte sans aucune assertion réelle.

**Correctif suggéré :** exiger au moins un `regressionPin` et un `indexFingerprint`, ainsi que les champs de schéma obligatoires. Refuser explicitement un jeu de pins vide.

### P0-03 — Un qrel explicite de grade `0` devient pertinent

**Statut : corrigé sur `main`.**

**Emplacement :** `bench/LexiSharp.Cli/Program.cs:720-738`

Le grade par défaut vaut `1` et n’est remplacé que si le grade parsé est `> 0`. Un grade explicite `0` reste donc à `1`.

**Reproduction exécutée :** un document `a.txt = "alpha"`, une requête `q1 = "alpha"`, qrels `q1\ta.txt\t0`.

**Sortie :**

```text
Queries: 1 (1 judged)
BM25  nDCG@10=1.0000  MAP@10=1.0000  MRR@10=1.0000  R@10=1.0000 ...
```

**Impact :** inflation directe des métriques et du nombre de requêtes jugées.

**Correctif suggéré :** distinguer « colonne absente/non parsable » de « grade parsé ». Un grade `0` doit rester `0`; seul l’absence de grade doit conserver le défaut binaire `1`.

---

## P1 — Bugs haute priorité

### P1-01 — Remplacer/supprimer un document peut supprimer ses postings de l’overlay segmenté

**Statut : corrigé sur `main`.**

**Emplacement :** `src/LexiSharp/Indexing/SegmentOverlay.cs:636-641`, `690-695`, `703-731`

`RemovePostings()` ne réinitialise pas `TermPositions.LastOrdinal` lorsque le terme subsiste dans un document antérieur. Si l’ordinal est réutilisé, `AppendSpans`/`AddStrings` pense que le terme a déjà été compté pour ce document et n’ajoute aucun posting.

**Preuve exécutée :** avec `a="alpha"`, huit documents `"beta"`, puis `b="alpha beta"`, remplacer `b` à texte identique :

```text
avant : dfAlpha=2, dfBeta=9, bTf=1
après : dfAlpha=1, dfBeta=8, bTf=1, terms=alpha|beta
candidates=a
```

Le document reste présent mais n’est plus retrouvable par ses postings.

**Impact :** résultats et statistiques silencieusement faux après mutation d’un store segmenté.

**Correctif suggéré :** réinitialiser `LastOrdinal`/`CurrentFrequency` lors du retrait d’un posting, ou gérer explicitement l’état « ordinal réutilisé ».

### P1-02 — `ExcludedDocumentIds` est ignoré sur le chemin de recherche id-only

**Emplacement :** `src/LexiSharp/Ranking/RankedTextSearchEngine.cs:619-657`, `684-690`

Le chemin id-only met `documentFree` à true dès qu’il n’y a ni filtre ni facettes. `ScoreCandidate` n’applique l’exclusion que si `document is not null`.

**Preuve exécutée :** store segmenté avec `d1="alpha"`, `d2="alpha"`, exclusion de `d1` :

```text
excluded=d1:0.470004,d2:0.470004
```

**Impact :** un document explicitement exclu revient dans les résultats.

**Correctif suggéré :** appliquer `PostgresDocumentExclusion`/l’exclusion par identifiant avant tout scoring, indépendamment du chargement du document.

### P1-03 — Le flou et l’expansion détruisent les opérateurs `+`, `-` et les scopes de champs

**Emplacements :**

- `src/LexiSharp/Search/LexiSharpIndex.cs:542-569`
- `src/LexiSharp/Expansion/ExpandingTextSearchEngine.cs:46`, `165-200`

Les deux chemins ne reconnaissent comme syntaxe explicite que `~`, `*` et `"`. Ils tokenisent ensuite la requête et la reconstruisent, supprimant `+`, `-` et `title:`.

**Preuves exécutées :**

```text
+title:omega -> d2,d1,d3 au lieu de d1
-omega       -> d2,d1,d3 au lieu de d4
Expanding -alpha -> d1 au lieu de d2
```

**Impact :** les contraintes obligatoires/interdites et les scopes deviennent silencieusement des termes libres.

**Correctif suggéré :** utiliser `QuerySyntax.Detect`/le parseur pour reconnaître toute syntaxe explicite, ou réécrire les atomes syntaxiques sans les déconstruire.

### P1-04 — `ReformulatingTextSearchEngine` pagine avant la fusion

**Emplacement :** `src/LexiSharp/Expansion/ReformulatingTextSearchEngine.cs:109-123`, `179-205`

Chaque variante est recherchée avec `Offset`/`Limit` déjà appliqués. La fusion travaille sur des pages locales tronquées. `FuseRrf` ignore ensuite `Offset`, et la branche bayésienne ne refait aucun cut final.

**Preuve exécutée :** fusion complète attendue `d1,d4,d2,d3` :

```text
Limit=1 Offset=0 -> d2 (attendu d1)
Limit=1 Offset=1 -> d1 (attendu d4)
Bayesian Limit=1 Offset=0 -> d2,d3 (deux résultats)
```

**Impact :** pagination, offset, seuil minimum et profondeur de candidats incorrects.

**Correctif suggéré :** récupérer un pool suffisamment profond pour chaque variante, fusionner, puis appliquer une seule fois `Offset`, `Limit` et `MinimumScore`.

### P1-05 — Les positions paresseuses deviennent fausses après posting plat ou `Clear()`

**Emplacements :** `src/LexiSharp/Indexing/InMemoryTextIndex.cs:1243-1260`, `1272-1339`, `1733-1766`

Avec `storePositions:false`, `BuildFlatPosting` alloue `Σ frequencies` positions mais recopie des tableaux vides : le cache plat reste rempli de zéros. `Clear()` ne vide pas non plus `_positionCache`.

**Preuves exécutées :**

```text
10 documents "alpha beta"
Search("alpha beta") -> 10 résultats
Search("\"alpha beta\"") -> aucun

après Clear puis "gamma alpha" :
positions(alpha) = [0] au lieu de [1]
phrase "gamma alpha" -> aucun
```

**Impact :** faux négatifs/faux positifs pour les phrases après une recherche accumulée, un calcul de borne ou une réindexation.

**Correctif suggéré :** ne pas publier de cache plat positionnel si les positions ne sont pas stockées; invalider les caches de positions à chaque `Clear`, `Remove` et mutation.

### P1-06 — `GetTerms` expose la liste interne mutable de l’index

**Emplacement :** `src/LexiSharp/Indexing/InMemoryTextIndex.cs:1266-1269`

`_tokens` est une `List<string>` retournée directement comme `IReadOnlyList<string>`.

**Preuve exécutée :**

```csharp
((List<string>)index.GetTerms("d")).Clear();
index.Remove("d");
```

Résultat : `Count=0`, mais `DocumentFrequency("alpha")=1` et `VocabularySize=2`.

**Impact :** un appelant peut corrompre les postings/statistiques et empêcher leur nettoyage correct.

**Correctif suggéré :** retourner une copie, un `ReadOnlyCollection` ou une vue réellement en lecture seule.

### P1-07 — Le KNN lexical indexe des tableaux actifs avec des ordinaux persistants

**Emplacement :** `src/LexiSharp/Classification/NearestNeighborClassifier.cs:741-742`, `787`, `843-876`

Les tableaux sont loués pour `_indexById.Count`, mais les postings conservent des ordinaux allant jusqu’à l’ancien `_documents.Count`.

**Reproduction exécutée :** 20 documents alternant `alpha`/`beta`, retrait des IDs `1,3,5,7`, puis `Predict("alpha")`.

```text
active=16
predict=IndexOutOfRangeException
```

**Impact :** crash reproductible après suppressions.

**Correctif suggéré :** dimensionner les tableaux sur l’espace ordinal (`_documents.Count`) ou compacter/reindexer les postings; nettoyer les tableaux loués.

### P1-08 — Le retrain en ligne oublie les exemples appris incrémentalement

**Emplacement :** `src/LexiSharp/Classification/OnlineClassificationEvaluator.cs:377-412`

Le chemin incrémental appelle `Learn` puis retourne sans ajouter le document à `accumulated`. Au retrain, `RebuildSeenCategories` reconstruit l’ensemble uniquement depuis `accumulated`, faisant disparaître les catégories apprises incrémentalement.

**Reproduction exécutée :** warmup `[warm]`, stream `d1(C), d2(B), d3(C)`, retrain tous les deux exemples :

```text
train=[warm]
train=[warm,d2]
category:seen = 0
category:never-seen = 3
```

**Impact :** perte de données à chaque retrain et buckets d’évaluation faux.

**Correctif suggéré :** ajouter chaque exemple appris à `accumulated`, même via `Learn`; ne jamais effacer l’historique des catégories vues lors d’un rebuild.

### P1-09 — Le quantile conformal hors plage est écrêté au lieu de valoir `+∞`

**Emplacement :** `src/LexiSharp/Classification/ConformalClassifier.cs:181-192`, `254-256`

Quand `ceil((n+1)(1-α)) > n`, la correction split-conforme finie exige `q=+∞`. Le code écrête au dernier score observé.

**Reproduction exécutée :** un exemple de calibration, `alpha=0.1`, `minCalibrationSize=0`, score de non-conformité `0.4`, prédiction de test `p(A)=p(B)=0.5`.

```text
calibrated=True q=0.4
test set count=0
```

**Impact :** la garantie de couverture annoncée n’est plus respectée; de nouveaux cas pires que tous les scores de calibration peuvent être exclus.

**Correctif suggéré :** poser `q=double.PositiveInfinity` lorsque le rang requis dépasse `n`, et inclure alors toutes les catégories.

### P1-10 — `index:null` désactive entièrement l’expansion contextuelle

**Emplacement :** `src/LexiSharp/Expansion/ContextualExpansionSearchEngine.cs:368-383`, `459-471`

La documentation promet une rareté neutre (`Idf=1`) sans index, mais `DocFreq` retourne `0` et la boucle écarte tout terme `df<=0` sans condition.

**Reproduction exécutée :** corpus `hello world` / `goodbye world`, requête `hello` :

```text
index null -> [1]
index fourni -> [1,2]
```

**Impact :** le mode explicitement documenté « index may be null » n’effectue aucune expansion.

**Correctif suggéré :** ne filtrer `df<=0` que lorsque `_index` est non nul.

### P1-11 — `PostgresSparseSearchEngine.Index()` n’est pas atomique et peut épuiser le pool

**Statut : corrigé sur `main`; tests d’intégration ajoutés, validation live à exécuter en CI.**

**Emplacement :** `src/LexiSharp.Postgres/PostgresSparseSearchEngine.cs:175-193`, `224-231`

`Index()` ouvre une connexion, exécute `TRUNCATE`, puis appelle `Add()` pour chaque document. Chaque `Add()` ouvre une autre connexion et valide séparément.

**Validation statique :** aucune transaction n’englobe le truncate et les insertions; la première connexion reste louée pendant tout l’appel.

**Impact :**

- ancien corpus détruit avant qu’une erreur d’embedding/insertion n’interrompe le nouveau;
- index partiellement committé;
- avec `MaxPoolSize=1`, les `Add()` attendent une connexion déjà retenue par `Index()`.

**Correctif suggéré :** une seule connexion et une transaction pour tout `Index`; calculer les embeddings avant d’ouvner la transaction si nécessaire.

### P1-12 — Les writers fuzzy et ParadeDB corrompent le `tsv` et les champs partagés

**Emplacements :**

- `src/LexiSharp.Postgres/PostgresFuzzySearchEngine.cs:383-423`
- `src/LexiSharp.Postgres/ParadeDB/ParadeDBTextSearchEngine.cs:342-349`

Les deux writers mettent à jour `content`, `category` et `fields`, mais jamais `tsv`. Le writer fuzzy omet aussi totalement `text_fields`.

**Validation statique :** le contrat de table partagée est explicite dans `PostgresSchema` et `docs/backends.md`.

**Impact :**

- document inséré par fuzzy/ParadeDB : `tsv=NULL`, invisible pour lexical/BM25;
- document lexical existant mis à jour : `tsv` périmé, ancien texte toujours recherché;
- `TextFields` perdus dans les résultats fuzzy.

**Correctif suggéré :** réutiliser le writer partagé et l’expression `TsvExpression` pour toutes les insertions/mises à jour; persister et relire `text_fields`.

### P1-13 — ParadeDB supprime toute limite de lignes dès qu’un filtre est présent

**Emplacement :** `src/LexiSharp.Postgres/ParadeDB/ParadeDBTextSearchEngine.cs:219-225`, `268-305`

Avec filtre, `limitClause` est vide et le paramètre `limit` n’est pas ajouté. Tous les matches sont lus et matérialisés avant le filtrage C#.

**Validation statique :** contredit `docs/backends.md:485-486`, qui affirme une limite de 100 000 lignes par requête.

**Impact :** une requête large peut transférer et retenir tout le corpus malgré `Limit`.

**Correctif suggéré :** pousser les filtres compatibles en SQL, ou lire par lots/curseur avec une borne dure; appliquer `FetchLimit` même au fallback mémoire.

### P1-14 — La démo utilise les qrels du corpus intégré pour tous les corpus BEIR

**Emplacement :** `samples/LexiSharp.Demo/DemoSearchService.cs:114-153`, `344-380`

Les requêtes `auth-*`, `ir-*`, `db-*` et leurs IDs pertinents sont codés en dur, quel que soit `--corpus`.

**Impact :** `/api/eval-search` renvoie des nDCG nuls sur `nfcorpus`, `scifact` ou `arguana`, indépendamment de la qualité réelle. Le repli `_bayesian = _hybrid` reste aussi présenté comme « Bayesian · fusion ».

**Correctif suggéré :** charger les requêtes/qrels du corpus sélectionné; nommer le lane « RRF fallback » lorsque la calibration bayésienne est indisponible.

### P1-15 — Les explications de la plupart des lanes sont celles de l’hybride

**Emplacement :** `samples/LexiSharp.Demo/DemoSearchService.cs:414-477`

Après les cas lexical/semantic/dense, tous les autres lanes passent par `_hybrid.SearchWithDetails`.

**Impact :** pour `segment`, `rerank`, `mmr`, `cascade`, `bayesian` et `feedback-*`, le score, les contributeurs et le mode affichés ne correspondent pas à la lane cliquée.

**Correctif suggéré :** expliquer via le moteur/reranker propre à chaque lane et utiliser son score final.

### P1-16 — `--top-k < 10` est mesuré puis étiqueté `@10`

**Emplacements :** `bench/LexiSharp.Eval/Evaluation.cs:745-778`, `bench/LexiSharp.Eval/Program.cs:2074`

La récupération utilise `topK`, mais toutes les métriques utilisent `MetricDepth.Cutoff` fixé à 10. L’aide présente pourtant `--top-k` comme « retrieval depth and metric cutoff ».

**Reproduction :** `--top-k 1` ne récupère qu’un résultat, puis publie des colonnes `nDCG@10`, `MAP@10`, etc.

**Impact :** métrique tronquée publiée sous une profondeur qu’elle n’a pas mesurée.

**Correctif suggéré :** exiger `topK >= MetricDepth.Cutoff` pour le protocole @10, ou rendre la profondeur métrique cohérente avec l’option et l’en-tête.

### P1-17 — L’évaluation en ligne de la démo évalue aussi son warm-up

**Emplacement :** `samples/LexiSharp.Demo/DemoClassificationService.cs:241-248`

`warmup = Take(5)`, puis `stream = Select(...)` reprend également les cinq premiers documents.

**Impact :** fuite de données et métriques « predict-then-learn » artificiellement optimistes.

**Correctif suggéré :** construire le flux avec `Skip(warmup.Count)`.

### P1-18 — La version du cache d’index est écrite mais jamais vérifiée

**Emplacement :** `bench/LexiSharp.Eval/IndexCache.cs:36-37`, `60-116`, `161-176`

`Save()` écrit `version=StampVersion`; `LoadOrBuild()` ne lit jamais ce champ. Le champ `dataset` n’est pas non plus validé.

**Impact :** un cache issu d’une ancienne arithmétique peut être accepté si les autres empreintes restent identiques.

**Correctif suggéré :** refuser/reconstruire si `version` ou `dataset` ne correspond pas; tester le cas explicitement.

### P1-19 — Plusieurs erreurs d’arguments deviennent des crashes non gérés

**Emplacements :**

- `bench/LexiSharp.Cli/Program.cs:100-158` (parsing avant le `try` de la ligne 188), `486`, `914-917`
- `bench/LexiSharp.Eval/Program.cs:200-211`

**Reproduction exécutée :**

```text
lexisharp benchmark ... --top-k nope
Unhandled exception. System.ArgumentException ...
Exit code: 134 (SIGABRT)
```

Le dispatch `search` et `SegmentCommands.Run` contourne aussi le `try` principal.

**Impact :** une erreur utilisateur produit un stack trace et un crash au lieu d’un diagnostic propre.

**Correctif suggéré :** placer parsing et dispatch dans une frontière d’erreurs commune; retourner un code d’usage stable (`2`) pour les arguments invalides.

---

## P2 — Bugs de priorité moyenne

Dans les tableaux, `Ranking/`, `Classification/`, etc. sont relatifs à `src/LexiSharp`; `Postgres/` à `src/LexiSharp.Postgres`; `Onnx/` à `src/LexiSharp.Onnx`; `AspNetCore/` à `src/LexiSharp.AspNetCore`.

| ID | Défaut | Emplacement | Conséquence / preuve |
|---|---|---|---|
| CORE-007 | Query Likelihood compte les répétitions dans le plan mais pas dans `Score`/`Explain` | `Ranking/QueryLikelihoodScorer.cs:50`, `110`, `164-185` | `Score(["alpha","alpha"]) == Score(["alpha"])`, mais `Search("alpha alpha")` double le score; explication incohérente. |
| CORE-008 | `HybridTextSearchEngine.Index` énumère deux fois une source à usage unique | `Hybrid/HybridTextSearchEngine.cs:98-104` | `InvalidOperationException`, premier moteur indexé, second vide. |
| CORE-009 | `SymbolTerms` est ignoré en segmentation plate | `Linguistics/Tokenizer.cs:263-321`, `340-346` | `a©b -> a\|b`; avec un joiner, `©` est bien émis. |
| CORE-010 | Les stop words personnalisés ne sont pas rendus insensibles à la casse | `Linguistics/Tokenizer.cs:76-80`; `TokenizerOptions.cs:30` | `HashSet(Ordinal){"THE"}` ne filtre pas `THE`. |
| CORE-011 | Une clé vide dans `TextFields` écrase les statistiques du champ par défaut | `Core/TextFields.cs:40-41`; `Indexing/InMemoryTextIndex.cs:884`, `1004-1038` | longueur plate `2`, champ défaut `1`, moyenne `2`, positions du corps vides. |
| CORE-012 | `EstimateCandidateCount` ignore `ParseQuerySyntax:false` | `Ranking/RankedTextSearchEngine.cs:2158-2176` | `-alpha` en mode littéral est estimé à `0` au lieu de `1`. |
| CORE-013 | La télémétrie compte les matches au lieu des documents scorés | `Ranking/RankedTextSearchEngine.cs:713-722`, `792-797` | Boolean `AllTerms` : 3 documents scorés, stage `candidates=1`. |
| CORE-014 | L’intervalle « ECE » bootstrap en réalité la MAE | `Ranking/CalibrationMetrics.cs:103-136` | ECE ponctuel ≈0, intervalle `[0.2,0.5]` calculé sur `abs(p-outcome)`. |
| CORE-015 | `ScoreConfidence` donne une confiance positive à des scores infinis | `Ranking/ScoreConfidence.cs:68-70`, `145-178` | `Compute([+Infinity])=1`; ZScore `[+Infinity,1] -> 0.5`. |
| CORE-016 | `SumScoreNormalizer` déborde sur des scores finis | `Hybrid/SumScoreNormalizer.cs:37-47` | deux `double.MaxValue` -> `Scale=Infinity`, `Apply(MaxValue)=0`. |
| CORE-017 | nDCG exponentiel renvoie `NaN` pour une relevance finie valide | `Ranking/RetrievalMetrics.cs:185-212`, `521-575` | relevance `1024` -> `Infinity/Infinity=NaN`. |
| CORE-018 | Les cross-encoders acceptent `minimumScore=NaN` | `Hybrid/CrossEncoderReranker.cs:35-47`, `78`; `AsyncCrossEncoderReranker.cs:19-31`, `58` | le seuil est silencieusement désactivé; `MaxSimReranker` refuse déjà ce cas. |
| ML-005 | `DecisionTreeOptions.Alpha` n’est pas persisté | `Classification/DecisionTreeClassifier.cs:1344-1354`, `1708-1720` | après `Reinforce` + save/load, la distribution change (`B=0.5045 -> 0.5238`). |
| ML-006 | `VocabularyOverlapGate` ne renormalise pas les probabilités survivantes | `Classification/VocabularyOverlapGate.cs:108-125` | `A=0.7,B=0.3`, A filtré -> `B=0.3` au lieu de `1`. |
| ML-007 | Le bootstrap macro-F1 ignore les abstentions dans la matrice de confusion | `Classification/OnlineEvaluationStatistics.cs:145-161` | `actual=[A,A,B]`, `pred=[A,null,B]` -> accuracy `2/3`, macro bootstrap `1` au lieu de `5/6`. |
| ML-008 | Le zéro implicite d’une feature numérique absente n’est pas standardisé | `Classification/LinearClassifier.cs:272-278`, `842-857` | feature absente `A≈0.5008`, zéro explicite `A≈0.9980`. |
| ML-009 | La similarité cosine déborde en `float` sur des vecteurs finis | `Hybrid/VectorSimilarity.cs:36-55`, `468-496` | centroïdes `[1e20]`/`[0]` -> probabilités `NaN`. |
| ML-010 | La standardisation linéaire peut faire disparaître une feature finie | `Classification/LinearClassifier.cs:242-279` | valeurs `1e200`/`2e200` -> variance `NaN`, écart-type traité comme `0`, prédictions identiques. |
| ML-011 | Naive Bayes class-specific ignore les poids de `IWeightedPredictor` | `Classification/NaiveBayesClassifier.cs:1183-1224` | `alpha(0.01), beta(1)` -> `A=B=0.5`; le mode classique renvoie `B=0.6651`. |
| ML-012 | `PmiTermExpander` dépasse ses plafonds globaux et par entrée | `Expansion/PmiTermExpander.cs:198-232` | `MaxTotalTerms=1` renvoie 3 termes; `MaxTermsPerInputTerm=0` en renvoie 1. |
| ML-013 | Une température positive extrême produit des probabilités `NaN` | `Classification/NaiveBayesClassifier.cs:947-974`, `1307-1337` | `Temperature=double.Epsilon` -> `A=NaN,B=NaN`. |
| PG-004 | `ContentField` personnalisé est ignoré par les writers fuzzy/ParadeDB | `PostgresFuzzySearchEngine.cs:383-405`; `ParadeDB/ParadeDBTextSearchEngine.cs:342-359` | l’index interroge `label`, mais `Add` écrit toujours `content`. Validation statique, serveur absent. |
| PG-005 | WordPiece renvoie plusieurs `[UNK]` pour un mot partiellement inconnu | `Onnx/BertWordPieceTokenizer.cs:192-238` | vocab `play`, texte `playing` -> `4,1,1,1` au lieu d’un seul `[UNK]`. |
| PG-006 | Le fingerprint SentencePiece ignore `IdMap` | `Onnx/SentencePieceOnnxTokenizer.cs:105-110` | mappings `+1`/`+2` -> IDs `13`/`14`, empreintes égales. |
| PG-007 | La signature dense peut entrer en collision et omet `OutputName` | `Onnx/OnnxTextEncoder.cs:160-180` | préfixes `a\|b`/`c` et `a`/`b\|c` -> signature identique; changement de sortie non couvert. |
| PG-008 | Une tâche ONNX annulée mais déjà en file attend le travail précédent | `Onnx/OnnxInferenceScheduler.cs:30-73` | après annulation, tâche encore en attente après 250 ms; elle ne se termine qu’après libération du worker. |
| PG-009 | La route HTTP ignore `highlightMaxSnippets` et `highlightPadding` | `AspNetCore/LexiSharpSearchEndpointBuilder.cs:34-58` | route `snippets=1`, appel direct au handler avec les mêmes paramètres `snippets=0`. |
| PG-010 | Les coordonnées du vocabulaire sparse ne sont pas validées contre `Dimension` | `Postgres/PostgresSparseOptions.cs:94-113`; `PostgresSparseSearchEngine.cs:383-393` | `coordinate=5, Dimension=3` accepté puis `Add` échoue avec « Coordinate must be within 1..3 ». |
| CLI-010 | Chaque démarrage de la démo laisse un segment-store temporaire | `samples/LexiSharp.Demo/DemoSearchService.cs:204-253` | répertoire `lexisharp-demo-<GUID>` sans `Dispose`/`Directory.Delete`, contrairement au commentaire. |
| CLI-011 | ApiDocs peut documenter un type public imbriqué dans un type interne | `bench/LexiSharp.ApiDocs/ApiSurface.cs:115-119` | `NestedPublic` accepté sans vérifier l’accessibilité effective des types englobants. |
| CLI-012 | Le cache de reranking accepte `NaN` et les scores infinis | `bench/LexiSharp.Eval/CachedReranker.cs:267-286` | `float.TryParse` sans contrôle `float.IsFinite`; scores invalides stockés. |
| CLI-013 | Le rappel de quantification est faux pour moins de dix documents | `bench/LexiSharp.Benchmarks/QuantizationLane.cs:158-166` | `--sizes 5` : dénominateur `queries*10`, recall plafonné à `0.5`. |
| CLI-014 | `ProfileHost` laisse des répertoires fixes non nettoyés | `bench/LexiSharp.Benchmarks/ProfileHost.cs:41-46` | `lexisharp-profile-<i>` recréé à chaque run, store non fermé, aucune suppression. |
| CLI-015 | `--top-k` négatif produit un manifest SPLADE invalide | `bench/LexiSharp.Eval/sparse/encode_splade.py:139`, `201-202`, `260` | `-1` est traité comme « tous les termes », puis écrit `top_k=-1`, refusé par le lecteur. |

---

## P3 — Bugs de priorité faible

| ID | Défaut | Emplacement | Conséquence / preuve |
|---|---|---|---|
| PG-011 | Un payload MessagePack `nil` provoque une `NullReferenceException` | `MessagePack/MessagePackTextIndexPersistence.cs:110-121`; `MessagePackSparseIndexPersistence.cs:96-107` | entrée invalide échappe au contrat `InvalidOperationException`. Reproduction : octet `0xC0` -> `NullReferenceException`. |
| DOC-001 | Les liens relatifs de la documentation publiée sortent du site | `docs/index.md:108`; `docs/indexing.md:410`; `docs/evaluation.md:133,324,373,705`; `docs/ranking.md:234`; `docs/SPLADE.md:38,121` | `/LexiSharp/benchmarks.md`, `/CHANGELOG.md` et `/LexiSharp/bench/...` renvoient tous `404`. |
| CI-001 | La gate de publication accepte tout job critique « skipped » | `.github/workflows/publish.yml:27-34` | la condition accepte `success` **ou** `skipped` pour tout nom sauf `publish`; un job build/test ajouté avec un `if` pourrait être ignoré sans bloquer la release. |
| CI-002 | Le cache des modèles ONNX ne se rafraîchit jamais avec les scripts/sources | `.github/workflows/onnx-compatibility.yml:31-41`; `tests/LexiSharp.Onnx.Tests/fixtures/fetch-*.sh` | clé `onnx-real-models-minilm-e5-gpt2-v1` fixe, URLs `resolve/main`; après premier cache, les scheduled runs ne re-téléchargent jamais. |
| SCRIPT-001 | `--repeats 0` peut faire passer le test de déterminisme sans exécution | `scripts/reproducibility.sh:40-48`, `149-164` | reproduction : fonction avec `REPEATS=0` et `dotnet` toujours en erreur -> « 0 repetitions, all byte-identical », exit `0`. |
| SCRIPT-002 | Les versions des fixtures Python sont écrites en dur | `scripts/generate-calibration-fixture.py:84`; `scripts/generate-classification-stats-fixtures.py:139` | le JSON annonce scikit-learn `1.9.1` / SciPy `1.18.1` même si le script tourne avec une autre version. |

---

## Vérifications effectuées

### Résultats verts

- Build Release complet : **0 avertissement, 0 erreur**.
- Tests principaux Debug (avant les nouveaux tests de correction) : **3 304 réussis**, 188 ignorés, 0 échec.
- Tests principaux Release : **3 309 réussis**, 190 ignorés, 0 échec.
- Tests ONNX : **146 réussis**, 6 ignorés, 0 échec.
- Golden master : **132 classements inchangés**, 0 dérive.
- Documentation d’API : `docs/api.md` à jour.
- Pack des quatre packages optionnels : réussi, dépendances et symboles présents.
- Audit NuGet des packages/tests/benchmarks : aucune vulnérabilité connue remontée.

### Reproductions complémentaires

Des harnais temporaires hors dépôt ont confirmé les cas cœur, classification, ONNX, MessagePack, HTTP et CLI. Les sorties principales sont incluses ci-dessus.

### Limites de la revue

- PostgreSQL/ParadeDB n’ont pas été exécutés faute de serveur configuré ; les bugs PostgreSQL listés en P1-11 à P1-13, PG-004 et PG-010 sont validés par le code, les contrats et les tests existants, pas par une requête live.
- Les six tests ONNX sur modèles réels ont été ignorés faute de modèles téléchargés.
- Le SDK du dépôt (`10.0.403`) n’est pas installé sur cette machine. Les commandes ont été exécutées depuis `/tmp/opencode` avec le SDK `10.0.114`, sans modifier `global.json` ni les lockfiles.
- Cette revue ne prouve pas l’absence d’autres bugs ; elle documente les défauts confirmés dans le périmètre examiné.

## Ordre de correction recommandé

1. **P0-01, P0-02, P1-11, P0-03, P1-01** : les cinq bugs du classement par impact.
2. **P1-12, P1-13, P1-02** : corruption de la table partagée, borne mémoire et fuite de documents exclus.
3. **P1-07, P1-08, P1-04** : crashes KNN, perte d’exemples au retrain et pagination fausse après fusion.
4. Traiter les autres P1 selon les chemins réellement utilisés par l’application.
5. Traiter ensuite les P2/P3, en ajoutant un test de régression pour chaque correctif.
