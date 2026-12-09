# Generated areas

Each JSON file here is the recipe `tales gen bake` wrote for one area file
of this module: the generator, seed, instance, parameters and output file.
Nothing in this folder is loaded.

To make an area again, run the command `tales gen bake` printed, or build
it from the recipe:

    tales gen bake <generator> --module <this module> --seed <seed> --instance <instance> --param <name>=<value>... --out <out>

Change the generator (or its fragments) rather than the area file, then
bake again. `tales gen run` with the same options shows the canvas and
`--trace` shows it after each layer.