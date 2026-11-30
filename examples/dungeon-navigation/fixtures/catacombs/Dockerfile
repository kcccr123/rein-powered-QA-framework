FROM qa-dungeon-trials:local
COPY . /catacombs
RUN chmod +x /catacombs/CatacombsTrials.x86_64
ENTRYPOINT ["qa-run-trial", "--", "/catacombs/CatacombsTrials.x86_64", "-batchmode", "-nographics", "-logFile", "/qa/output/unity.log"]
