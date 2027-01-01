// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.Core;

/// <summary>
/// Deterministic 7-language (zh-CN, zh-TW, en-US, ja-JP, ko-KR, ru-RU, es-ES) display localization for
/// discovered game attributes and reflected CVars. Presentation only: never alters field identity, binding, or write guards.
/// </summary>
public static class TrainerFieldLocalization
{
    static readonly IReadOnlyDictionary<string, (string ZhTw, string En, string Ja, string Ko, string Ru, string Es)> ExactConceptTranslations =
        new Dictionary<string, (string, string, string, string, string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["infinitestamina"] = ("無限耐力開關", "Infinite Stamina", "無限スタミナ", "무한 스태미나", "Бесконечная выносливость", "Resistencia infinita"),
            ["unlimitedstamina"] = ("無限耐力開關", "Unlimited Stamina", "無限スタミナ", "무한 스태미나", "Бесконечная выносливость", "Resistencia ilimitada"),
            ["infinitehealth"] = ("無限生命開關", "Infinite Health", "無限HP", "무한 체력", "Бесконечное здоровье", "Salud infinita"),
            ["infinitehp"] = ("無限生命開關", "Infinite Health", "無限HP", "무한 체력", "Бесконечное здоровье", "Salud infinita"),
            ["infiniteammo"] = ("無限彈藥開關", "Infinite Ammo", "無限弾薬", "무한 탄약", "Бесконечные патроны", "Munición infinita"),
            ["unlimitedammo"] = ("無限彈藥開關", "Unlimited Ammo", "無限弾薬", "무한 탄약", "Бесконечные патроны", "Munición ilimitada"),
            ["infinitearrows"] = ("無限箭矢開關", "Infinite Arrows", "無限矢", "무한 화살", "Бесконечные стрелы", "Flechas infinitas"),
            ["unlimitedarrows"] = ("無限箭矢開關", "Unlimited Arrows", "無限矢", "무한 화살", "Бесконечные стрелы", "Flechas ilimitadas"),
            ["immunity"] = ("免疫度", "Immunity", "免疫", "면역", "Иммунитет", "Inmunidad"),
            ["maximmunity"] = ("最大免疫度", "Max Immunity", "最大免疫", "최대 면역", "Макс. иммунитет", "Inmunidad máxima"),
            ["infiniteoxygen"] = ("無限氧氣開關", "Infinite Oxygen", "無限酸素", "무한 산소", "Бесконечный кислород", "Oxígeno infinito"),
            ["actionsxpmultiplier"] = ("行動經驗倍率", "Actions XP Multiplier", "行動経験値倍率", "행동 경험치 배율", "Множитель опыта действий", "Multiplicador de EXP"),
            ["criticalhitdamagemul"] = ("暴擊傷害倍率", "Critical Hit Damage Multiplier", "クリティカルダメージ倍率", "치명타 피해 배율", "Множитель крит. урона", "Multiplicador de daño crítico"),
            ["bulletreloadspeed"] = ("子彈裝彈速度", "Bullet Reload Speed", "リロード速度", "재장전 속도", "Скорость перезарядки", "Velocidad de recarga"),
            ["infiniteenergy"] = ("無限能量開關", "Infinite Energy", "無限エネルギー", "무한 에너지", "Бесконечная энергия", "Energía infinita"),
            ["godmode"] = ("無敵模式開關", "God Mode", "無敵モード", "무적 모드", "Режим бога", "Modo dios"),
            ["cheatgodmode"] = ("無敵模式開關", "God Mode", "無敵モード", "무적 모드", "Режим бога", "Modo dios"),
            ["nodamage"] = ("免傷無敵開關", "No Damage", "ダメージ無効", "피해 무시", "Без урона", "Sin daño"),
            ["invincible"] = ("無敵開關", "Invincible", "無敵", "무적", "Неуязвимость", "Invencible"),
            ["invulnerable"] = ("無敵開關", "Invulnerable", "無敵", "무적", "Неуязвимость", "Invulnerable"),
            ["onehitkill"] = ("一擊必殺開關", "One-Hit Kill", "一撃必殺", "일격 필살", "Убийство с одного удара", "Muerte de un golpe"),
            ["nocooldown"] = ("無冷卻開關", "No Cooldown", "クールダウンなし", "쿨다운 없음", "Без перезарядки", "Sin enfriamiento"),
            ["maxhealth"] = ("最大生命", "Max Health", "最大HP", "최대 체력", "Макс. здоровье", "Salud máxima"),
            ["maxhp"] = ("最大生命", "Max Health", "最大HP", "최대 체력", "Макс. здоровье", "Salud máxima"),
            ["maxstamina"] = ("最大耐力", "Max Stamina", "最大スタミナ", "최대 스태미나", "Макс. выносливость", "Resistencia máxima"),
            ["maxmana"] = ("最大法力", "Max Mana", "最大MP", "최대 마나", "Макс. мана", "Maná máximo"),
            ["maxinventorysize"] = ("最大背包容量", "Max Inventory Size", "最大インベントリ容量", "최대 인벤토리 크기", "Макс. размер инвентаря", "Capacidad máxima de inventario"),
            ["carryweight"] = ("負重上限", "Carry Weight", "所持重量", "소지 무게", "Переносимый вес", "Peso máximo"),
            ["maxcarryweight"] = ("最大負重", "Max Carry Weight", "最大所持重量", "최대 소지 무게", "Макс. переносимый вес", "Peso máximo de carga"),
            ["healthregenerationenabled"] = ("生命回復開關", "Health Regeneration Enabled", "HP自動回復", "체력 회복 활성", "Регенерация здоровья", "Regeneración de salud"),
            ["maxstaminadrainenabled"] = ("最大耐力消耗開關", "Max Stamina Drain Enabled", "最大スタミナ消費", "최대 스태미나 소모", "Расход макс. выносливости", "Consumo de resistencia máx."),
            ["maxstaminadrainfactor"] = ("最大耐力消耗倍率", "Max Stamina Drain Factor", "最大スタミナ消費倍率", "최대 스태미나 소모 배율", "Коэфф. расхода выносливости", "Factor de consumo de resistencia"),
            ["maxstaminamultiplier"] = ("最大耐力倍率", "Max Stamina Multiplier", "最大スタミナ倍率", "최대 스태미나 배율", "Множитель макс. выносливости", "Multiplicador de resistencia máx."),
            ["maxhealthtotalmul"] = ("最大生命總倍率", "Max Health Total Multiplier", "最大HP合計倍率", "최대 체력 총 배율", "Общий множитель макс. здоровья", "Multiplicador total de salud máx."),
            ["furychargemultiplier"] = ("怒氣充能倍率", "Fury Charge Multiplier", "怒りチャージ倍率", "분노 충전 배율", "Множитель заряда ярости", "Multiplicador de carga de furia"),
            ["durabilitybonus"] = ("耐久加成", "Durability Bonus", "耐久度ボーナス", "내구도 보너스", "Бонус прочности", "Bonificación de durabilidad"),
            ["movespeed"] = ("移動速度", "Move Speed", "移動速度", "이동 속도", "Скорость движения", "Velocidad de movimiento"),
            ["sprintspeed"] = ("衝刺速度", "Sprint Speed", "ダッシュ速度", "질주 속도", "Скорость бега", "Velocidad de esprint"),
            ["walkspeed"] = ("行走速度", "Walk Speed", "歩行速度", "걷기 속도", "Скорость ходьбы", "Velocidad al caminar"),
            ["jumpheight"] = ("跳躍高度", "Jump Height", "ジャンプ力", "점프 높이", "Высота прыжка", "Altura de salto"),
            ["skillpoints"] = ("技能點", "Skill Points", "スキルポイント", "스킬 포인트", "Очки навыков", "Puntos de habilidad"),
            ["experiencepoints"] = ("經驗值", "Experience Points", "経験値", "경험치", "Очки опыта", "Puntos de experiencia"),
            ["falldamage"] = ("墜落傷害", "Fall Damage", "落下ダメージ", "낙하 피해", "Урон от падения", "Daño por caída"),
            ["health"] = ("生命", "Health", "HP", "체력", "Здоровье", "Salud"),
            ["hp"] = ("生命", "HP", "HP", "체력", "Здоровье", "Salud"),
            ["stamina"] = ("耐力", "Stamina", "スタミナ", "스태미나", "Выносливость", "Resistencia"),
            ["mana"] = ("法力", "Mana", "MP", "마나", "Мана", "Maná"),
            ["energy"] = ("能量", "Energy", "エネルギー", "에너지", "Энергия", "Energía"),
            ["armor"] = ("護甲", "Armor", "防御力", "방어구", "Броня", "Armadura"),
            ["shield"] = ("護盾", "Shield", "シールド", "보호막", "Щит", "Escudo"),
            ["ammo"] = ("彈藥", "Ammo", "弾薬", "탄약", "Патроны", "Munición"),
            ["money"] = ("金錢", "Money", "所持金", "소지금", "Деньги", "Dinero"),
            ["gold"] = ("金幣", "Gold", "ゴールド", "골드", "Золото", "Oro"),
            ["cash"] = ("現金", "Cash", "現金", "현금", "Наличные", "Efectivo"),
            ["durability"] = ("耐久", "Durability", "耐久度", "내구도", "Прочность", "Durabilidad"),
            ["fury"] = ("怒氣", "Fury", "怒り", "분노", "Ярость", "Furia"),
            ["experience"] = ("經驗", "Experience", "経験値", "경험치", "Опыт", "Experiencia"),
            ["xp"] = ("經驗", "XP", "経験値", "경험치", "Опыт", "EXP"),
            ["damage"] = ("傷害", "Damage", "ダメージ", "피해량", "Урон", "Daño"),
            ["attack"] = ("攻擊力", "Attack", "攻撃力", "공격력", "Атака", "Ataque"),
            ["defense"] = ("防禦力", "Defense", "防御力", "방어력", "Защита", "Defensa"),
            ["speed"] = ("速度", "Speed", "速度", "속도", "Скорость", "Velocidad"),
            ["hunger"] = ("飢餓", "Hunger", "空腹度", "배고픔", "Голод", "Hambre"),
            ["thirst"] = ("口渴", "Thirst", "水分", "갈증", "Жажда", "Sed"),
            ["oxygen"] = ("氧氣", "Oxygen", "酸素", "산소", "Кислород", "Oxígeno"),
            ["fuel"] = ("燃料", "Fuel", "燃料", "연료", "Топливо", "Combustible"),
            ["battery"] = ("電量", "Battery", "バッテリー", "배터리", "Батарея", "Batería"),
            ["stealth"] = ("潛行", "Stealth", "ステルス", "은신", "Скрытность", "Sigilo"),
            ["affinity"] = ("好感度", "Affinity", "好感度", "호감도", "Привязанность", "Afinidad")
        };

    static readonly IReadOnlyDictionary<string, (string En, string Ja, string Ko, string Ru, string Es)> WordGlossary =
        new Dictionary<string, (string, string, string, string, string)>(StringComparer.Ordinal)
        {
            ["max"] = ("Max", "最大", "최대", "Макс.", "Máx."),
            ["maximum"] = ("Max", "最大", "최대", "Макс.", "Máx."),
            ["min"] = ("Min", "最小", "최소", "Мин.", "Mín."),
            ["minimum"] = ("Min", "最小", "최소", "Мин.", "Mín."),
            ["current"] = ("Current", "現在", "현재", "Тек.", "Actual"),
            ["base"] = ("Base", "基礎", "기본", "Баз.", "Base"),
            ["total"] = ("Total", "合計", "총", "Всего", "Total"),
            ["bonus"] = ("Bonus", "ボーナス", "보너스", "Бонус", "Bono"),
            ["infinite"] = ("Infinite", "無限", "무한", "Беск.", "Infinito"),
            ["unlimited"] = ("Unlimited", "無限", "무한", "Безлимит", "Ilimitado"),
            ["no"] = ("No", "なし", "없음", "Без", "Sin"),
            ["free"] = ("Free", "無料", "무료", "Бесплатно", "Gratis"),
            ["instant"] = ("Instant", "即時", "즉시", "Мгновенно", "Instantáneo"),
            ["health"] = ("Health", "HP", "체력", "Здоровье", "Salud"),
            ["hp"] = ("HP", "HP", "체력", "HP", "PS"),
            ["life"] = ("Life", "ライフ", "생명", "Жизнь", "Vida"),
            ["stamina"] = ("Stamina", "スタミナ", "스태미나", "Выносливость", "Resistencia"),
            ["mana"] = ("Mana", "MP", "마나", "Мана", "Maná"),
            ["energy"] = ("Energy", "エネルギー", "에너지", "Энергия", "Energía"),
            ["fury"] = ("Fury", "怒り", "분노", "Ярость", "Furia"),
            ["beast"] = ("Beast", "ビースト", "야수", "Зверь", "Bestia"),
            ["armor"] = ("Armor", "防御力", "방어구", "Броня", "Armadura"),
            ["shield"] = ("Shield", "シールド", "보호막", "Щит", "Escudo"),
            ["ammo"] = ("Ammo", "弾薬", "탄약", "Патроны", "Munición"),
            ["bullet"] = ("Bullet", "弾丸", "총알", "Пули", "Bala"),
            ["bullets"] = ("Bullets", "弾丸", "총알", "Пули", "Balas"),
            ["weapon"] = ("Weapon", "武器", "무기", "Оружие", "Arma"),
            ["firearm"] = ("Firearm", "銃器", "화기", "Огнестр.", "Arma de fuego"),
            ["firearms"] = ("Firearms", "銃器", "화기", "Огнестр.", "Armas de fuego"),
            ["flamethrower"] = ("Flamethrower", "火炎放射器", "화염방사기", "Огнемёт", "Lanzallamas"),
            ["pistol"] = ("Pistol", "ピストル", "권총", "Пистолет", "Pistola"),
            ["revolver"] = ("Revolver", "リボルバー", "리볼버", "Револьвер", "Revólver"),
            ["rifle"] = ("Rifle", "ライフル", "소총", "Винтовка", "Rifle"),
            ["shotgun"] = ("Shotgun", "ショットガン", "산탄총", "Дробовик", "Escopeta"),
            ["smg"] = ("SMG", "SMG", "기관단총", "ПП", "Subfusil"),
            ["sniper"] = ("Sniper", "スナイパー", "저격총", "Снайперская", "Francotirador"),
            ["grenade"] = ("Grenade", "グレネード", "수류탄", "Граната", "Granada"),
            ["knife"] = ("Knife", "ナイフ", "단검", "Нож", "Cuchillo"),
            ["sword"] = ("Sword", "剣", "검", "Меч", "Espada"),
            ["axe"] = ("Axe", "斧", "도끼", "Топор", "Hacha"),
            ["bow"] = ("Bow", "弓", "활", "Лук", "Arco"),
            ["arrow"] = ("Arrow", "矢", "화살", "Стрела", "Flecha"),
            ["arrows"] = ("Arrows", "矢", "화살", "Стрелы", "Flechas"),
            ["bolt"] = ("Bolt", "ボルト", "볼트", "Болт", "Virote"),
            ["marksman"] = ("Marksman", "マークスマン", "지정사수", "Марксман", "Tirador"),
            ["lockpick"] = ("Lockpick", "ロックピック", "락픽", "Отмычка", "Ganzúa"),
            ["craft"] = ("Craft", "クラフト", "제작", "Крафт", "Fabricación"),
            ["upgrade"] = ("Upgrade", "強化", "업그레이드", "Улучшение", "Mejora"),
            ["component"] = ("Component", "パーツ", "부품", "Компонент", "Componente"),
            ["fuel"] = ("Fuel", "燃料", "연료", "Топливо", "Combustible"),
            ["fire"] = ("Fire", "火炎", "화염", "Огонь", "Fuego"),
            ["medkit"] = ("Medkit", "回復キット", "구급상자", "Аптечка", "Botiquín"),
            ["bandage"] = ("Bandage", "包帯", "붕대", "Бинт", "Venda"),
            ["sawblade"] = ("Sawblade", "丸鋸刃", "톱날", "Пила", "Sierra"),
            ["launcher"] = ("Launcher", "ランチャー", "발사기", "Гранатомёт", "Lanzador"),
            ["pigments"] = ("Pigments", "顔料", "안료", "Пигменты", "Pigmentos"),
            ["crossbow"] = ("Crossbow", "クロスボウ", "석궁", "Арбалет", "Ballesta"),
            ["actions"] = ("Actions", "行動", "행동", "Действия", "Acciones"),
            ["hit"] = ("Hit", "ヒット", "명중", "Попадание", "Impacto"),
            ["buff"] = ("Buff", "バフ", "버프", "Бафф", "Mejora"),
            ["flame"] = ("Flame", "火炎", "화염", "Пламя", "Llama"),
            ["thrower"] = ("Thrower", "投擲", "투척", "Метатель", "Lanzador"),
            ["melee"] = ("Melee", "近接", "근접", "Ближний бой", "Cuerpo a cuerpo"),
            ["ranged"] = ("Ranged", "遠距離", "원거리", "Дальний бой", "A distancia"),
            ["durability"] = ("Durability", "耐久度", "내구도", "Прочность", "Durabilidad"),
            ["damage"] = ("Damage", "ダメージ", "피해", "Урон", "Daño"),
            ["attack"] = ("Attack", "攻撃", "공격", "Атака", "Ataque"),
            ["defense"] = ("Defense", "防御", "방어", "Защита", "Defensa"),
            ["crit"] = ("Crit", "クリティカル", "치명타", "Крит", "Crítico"),
            ["critical"] = ("Critical", "クリティカル", "치명타", "Крит", "Crítico"),
            ["speed"] = ("Speed", "速度", "속도", "Скорость", "Velocidad"),
            ["move"] = ("Move", "移動", "이동", "Движение", "Movimiento"),
            ["sprint"] = ("Sprint", "ダッシュ", "질주", "Бег", "Esprint"),
            ["walk"] = ("Walk", "歩行", "걷기", "Ходьба", "Caminar"),
            ["jump"] = ("Jump", "ジャンプ", "점프", "Прыжок", "Salto"),
            ["height"] = ("Height", "高さ", "높이", "Высота", "Altura"),
            ["gravity"] = ("Gravity", "重力", "중력", "Гравитация", "Gravedad"),
            ["fall"] = ("Fall", "落下", "낙하", "Падение", "Caída"),
            ["inventory"] = ("Inventory", "インベントリ", "인벤토리", "Инвентарь", "Inventario"),
            ["size"] = ("Size", "サイズ", "크기", "Размер", "Tamaño"),
            ["capacity"] = ("Capacity", "容量", "용량", "Вместимость", "Capacidad"),
            ["carry"] = ("Carry", "所持", "소지", "Переноска", "Carga"),
            ["weight"] = ("Weight", "重量", "무게", "Вес", "Peso"),
            ["money"] = ("Money", "所持金", "소지금", "Деньги", "Dinero"),
            ["gold"] = ("Gold", "ゴールド", "골드", "Золото", "Oro"),
            ["cash"] = ("Cash", "現金", "현금", "Наличные", "Efectivo"),
            ["coin"] = ("Coin", "コイン", "코인", "Монеты", "Moneda"),
            ["coins"] = ("Coins", "コイン", "코인", "Монеты", "Monedas"),
            ["xp"] = ("XP", "経験値", "경험치", "Опыт", "EXP"),
            ["experience"] = ("Experience", "経験値", "경험치", "Опыт", "Experiencia"),
            ["skill"] = ("Skill", "スキル", "스킬", "Навык", "Habilidad"),
            ["points"] = ("Points", "ポイント", "포인트", "Очки", "Puntos"),
            ["level"] = ("Level", "レベル", "레벨", "Уровень", "Nivel"),
            ["regen"] = ("Regen", "回復", "회복", "Реген.", "Regen."),
            ["regeneration"] = ("Regeneration", "回復", "회복", "Регенерация", "Regeneración"),
            ["recovery"] = ("Recovery", "回復", "회복", "Восстановление", "Recuperación"),
            ["drain"] = ("Drain", "消費", "소모", "Расход", "Consumo"),
            ["consumption"] = ("Consumption", "消費", "소모", "Расход", "Consumo"),
            ["cost"] = ("Cost", "コスト", "비용", "Стоимость", "Coste"),
            ["cooldown"] = ("Cooldown", "クールダウン", "쿨다운", "Перезарядка", "Enfriamiento"),
            ["reload"] = ("Reload", "リロード", "재장전", "Перезарядка", "Recarga"),
            ["multiplier"] = ("Multiplier", "倍率", "배율", "Множитель", "Multiplicador"),
            ["mul"] = ("Multiplier", "倍率", "배율", "Множитель", "Multiplicador"),
            ["mult"] = ("Multiplier", "倍率", "배율", "Множитель", "Multiplicador"),
            ["factor"] = ("Factor", "倍率", "배율", "Коэфф.", "Factor"),
            ["rate"] = ("Rate", "速度", "비율", "Скорость", "Tasa"),
            ["time"] = ("Time", "時間", "시간", "Время", "Tiempo"),
            ["duration"] = ("Duration", "持続時間", "지속시간", "Длительность", "Duración"),
            ["charge"] = ("Charge", "チャージ", "충전", "Заряд", "Carga"),
            ["enabled"] = ("Enabled", "有効", "활성", "Вкл.", "Activado"),
            ["enable"] = ("Enable", "有効化", "활성화", "Вкл.", "Activar"),
            ["disabled"] = ("Disabled", "無効", "비활성", "Выкл.", "Desactivado"),
            ["block"] = ("Block", "ブロック", "차단", "Блок", "Bloqueo"),
            ["during"] = ("During", "中", "중", "Во время", "Durante"),
            ["manual"] = ("Manual", "手動", "수동", "Ручной", "Manual"),
            ["scaled"] = ("Scaled", "補正", "비례", "Масштаб.", "Escalado"),
            ["relative"] = ("Relative", "相対", "상대", "Относ.", "Relativo"),
            ["loot"] = ("Loot", "戦利品", "전리품", "Добыча", "Botín"),
            ["drop"] = ("Drop", "ドロップ", "드롭", "Дроп", "Botín"),
            ["craft"] = ("Craft", "クラフト", "제작", "Крафт", "Fabricación"),
            ["crafting"] = ("Crafting", "クラフト", "제작", "Крафт", "Fabricación"),
            ["repair"] = ("Repair", "修理", "수리", "Ремонт", "Reparación"),
            ["stealth"] = ("Stealth", "ステルス", "은신", "Скрытность", "Sigilo"),
            ["hunger"] = ("Hunger", "空腹", "배고픔", "Голод", "Hambre"),
            ["thirst"] = ("Thirst", "水分", "갈증", "Жажда", "Sed"),
            ["oxygen"] = ("Oxygen", "酸素", "산소", "Кислород", "Oxígeno"),
            ["fuel"] = ("Fuel", "燃料", "연료", "Топливо", "Combustible"),
            ["battery"] = ("Battery", "バッテリー", "배터리", "Батарея", "Batería"),
            ["player"] = ("Player", "プレイヤー", "플레이어", "Игрок", "Jugador"),
            ["enemy"] = ("Enemy", "敵", "적", "Враг", "Enemigo"),
            ["item"] = ("Item", "アイテム", "아이템", "Предмет", "Objeto"),
            ["items"] = ("Items", "アイテム", "아이템", "Предметы", "Objetos"),
            ["slot"] = ("Slot", "スロット", "슬롯", "Слот", "Ranura"),
            ["slots"] = ("Slots", "スロット", "슬롯", "Слоты", "Ranuras"),
            ["limit"] = ("Limit", "上限", "한도", "Лимит", "Límite"),
            ["count"] = ("Count", "数", "수량", "Кол-во", "Cantidad"),
            ["amount"] = ("Amount", "量", "수량", "Кол-во", "Cantidad"),
            ["range"] = ("Range", "範囲", "범위", "Дальность", "Alcance"),
            ["radius"] = ("Radius", "半径", "반경", "Радиус", "Radio"),
            ["chance"] = ("Chance", "確率", "확률", "Шанс", "Probabilidad"),
            ["resist"] = ("Resist", "耐性", "저항", "Сопр.", "Resist."),
            ["resistance"] = ("Resistance", "耐性", "저항", "Сопротивление", "Resistencia"),
            ["reduction"] = ("Reduction", "軽減", "감소", "Снижение", "Reducción"),
            ["immunity"] = ("Immunity", "免疫", "면역", "Иммунитет", "Inmunidad"),
            ["heal"] = ("Heal", "回復", "치유", "Лечение", "Curación"),
            ["healing"] = ("Healing", "回復", "치유", "Лечение", "Curación"),
            ["recoil"] = ("Recoil", "反動", "반동", "Отдача", "Retroceso"),
            ["accuracy"] = ("Accuracy", "精度", "정확도", "Точность", "Precisión"),
            ["spread"] = ("Spread", "拡散", "탄퍼짐", "Разброс", "Dispersión"),
            ["clip"] = ("Clip", "マガジン", "탄창", "Магазин", "Cargador"),
            ["magazine"] = ("Magazine", "マガジン", "탄창", "Магазин", "Cargador"),
            ["dodge"] = ("Dodge", "回避", "회피", "Уклонение", "Esquiva"),
            ["parry"] = ("Parry", "パリィ", "패리", "Парирование", "Parada"),
            ["population"] = ("Population", "人口", "인구", "Население", "Población"),
            ["research"] = ("Research", "研究", "연구", "Исследование", "Investigación"),
            ["affinity"] = ("Affinity", "好感度", "호감도", "Привязанность", "Afinidad"),
            ["reputation"] = ("Reputation", "評判", "평판", "Репутация", "Reputación"),
            ["morale"] = ("Morale", "士気", "사기", "Мораль", "Moral"),
            ["unlock"] = ("Unlock", "アンロック", "해금", "Разблокировать", "Desbloquear"),
            ["all"] = ("All", "すべて", "전체", "Все", "Todo"),
            ["soul"] = ("Soul", "ソウル", "영혼", "Душа", "Alma"),
            ["souls"] = ("Souls", "ソウル", "영혼", "Души", "Almas"),
            ["stone"] = ("Stone", "ストーン", "돌", "Камень", "Piedra"),
            ["stones"] = ("Stones", "ストーン", "돌", "Камни", "Piedras"),
            ["corrupted"] = ("Corrupted", "穢れた", "타락한", "Оскверн.", "Corrupto"),
            ["hateful"] = ("Hateful", "憎悪の", "증오의", "Ненавист.", "Odioso"),
            ["minor"] = ("Minor", "下級", "하급", "Мал.", "Menor"),
            ["major"] = ("Major", "上級", "상급", "Бол.", "Mayor"),
            ["rogue"] = ("Rogue", "放浪の", "방랑", "Бродяч.", "Errante"),
            ["vile"] = ("Vile", "邪悪な", "사악한", "Мерзк.", "Vil"),
            ["wicked"] = ("Wicked", "邪念の", "불경한", "Злобн.", "Malvado"),
            ["crystal"] = ("Crystal", "クリスタル", "수정", "Кристалл", "Cristal"),
            ["shard"] = ("Shard", "欠片", "파편", "Осколок", "Fragmento"),
            ["essence"] = ("Essence", "エッセンス", "정수", "Эссенция", "Esencia"),
            ["ore"] = ("Ore", "鉱石", "광석", "Руда", "Mineral"),
            ["rune"] = ("Rune", "ルーン", "룬", "Руна", "Runa"),
            ["orb"] = ("Orb", "オーブ", "보주", "Сфера", "Orbe"),
            ["relic"] = ("Relic", "遺物", "유물", "Реликвия", "Reliquia"),
            ["potency"] = ("Potency", "威力", "위력", "Мощь", "Potencia"),
            ["mastery"] = ("Mastery", "熟練", "숙련", "Мастерство", "Maestría"),
            ["haste"] = ("Haste", "ヘイスト", "가속", "Спешка", "Celeridad"),
            ["reroll"] = ("Reroll", "リロール", "새로고침", "Переброс", "Reintento"),
            ["rerolls"] = ("Rerolls", "リロール回数", "새로고침", "Перебросы", "Reintentos"),
            ["banish"] = ("Banish", "追放", "제외", "Изгнание", "Destierro"),
            ["banishes"] = ("Banishes", "追放回数", "제외", "Изгнания", "Destierros"),
            ["revive"] = ("Revive", "復活", "부활", "Возрождение", "Revivir"),
            ["currency"] = ("Currency", "通貨", "화폐", "Валюта", "Moneda"),
            ["currencies"] = ("Currencies", "通貨", "화폐", "Валюта", "Monedas"),
            ["profile"] = ("Profile", "プロフィール", "프로필", "Профиль", "Perfil")
        };

    // Concise S2T character table for common gaming/UI characters when rendering zh-TW from zh-CN.
    static readonly IReadOnlyDictionary<char, char> SimplifiedToTraditional = new Dictionary<char, char>
    {
        ['无'] = '無', ['敌'] = '敵', ['开'] = '開', ['关'] = '關', ['弹'] = '彈', ['药'] = '藥',
        ['体'] = '體', ['护'] = '護', ['伤'] = '傷', ['击'] = '擊', ['杀'] = '殺', ['气'] = '氣',
        ['钱'] = '錢', ['币'] = '幣', ['经'] = '經', ['验'] = '驗', ['点'] = '點', ['级'] = '級',
        ['负'] = '負', ['动'] = '動', ['冲'] = '衝', ['跃'] = '躍', ['坠'] = '墜', ['枪'] = '槍',
        ['喷'] = '噴', ['掷'] = '擲', ['战'] = '戰', ['远'] = '遠', ['离'] = '離', ['减'] = '減',
        ['阻'] = '阻', ['断'] = '斷', ['启'] = '啟', ['满'] = '滿', ['总'] = '總', ['础'] = '礎',
        ['额'] = '額', ['剩'] = '剩', ['余'] = '餘', ['时'] = '時', ['间'] = '間', ['长'] = '長',
        ['数'] = '數', ['量'] = '量', ['围'] = '圍', ['径'] = '徑', ['几'] = '幾', ['机'] = '機',
        ['装'] = '裝', ['备'] = '備', ['槽'] = '槽', ['换'] = '換', ['制'] = '製', ['作'] = '作',
        ['潜'] = '潛', ['隐'] = '隱', ['饥'] = '飢', ['饿'] = '餓', ['氧'] = '氧', ['电'] = '電',
        ['声'] = '聲', ['译'] = '譯', ['测'] = '測', ['判'] = '判', ['现'] = '現', ['货'] = '貨',
        ['补'] = '補', ['给'] = '給', ['连'] = '連', ['疗'] = '療', ['复'] = '復', ['单'] = '單',
        ['锁'] = '鎖', ['载'] = '載', ['车'] = '車', ['门'] = '門', ['钥'] = '鑰', ['铁'] = '鐵',
        ['钢'] = '鋼', ['木'] = '木', ['矿'] = '礦', ['产'] = '產', ['质'] = '質', ['标'] = '標',
        ['变'] = '變', ['设'] = '設', ['节'] = '節', ['控'] = '控', ['台'] = '臺', ['规'] = '規',
        ['则'] = '則', ['进'] = '進', ['度'] = '度', ['态'] = '態', ['属'] = '屬', ['项'] = '項'
    };

    public static string NormalizeLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "zh-CN";
        string c = code.Trim();
        if (c.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
        if (c.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
        if (c.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en-US";
        if (c.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return "ja-JP";
        if (c.StartsWith("ko", StringComparison.OrdinalIgnoreCase)) return "ko-KR";
        if (c.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) return "ru-RU";
        if (c.StartsWith("es", StringComparison.OrdinalIgnoreCase)) return "es-ES";
        return "zh-CN";
    }

    public static string PendingJudgmentSuffix(string? languageCode) => NormalizeLanguage(languageCode) switch
    {
        "zh-TW" => "待判斷",
        "en-US" => "Pending",
        "ja-JP" => "判定待ち",
        "ko-KR" => "확인 필요",
        "ru-RU" => "На проверке",
        "es-ES" => "Pendiente",
        _ => "待判断"
    };

    public static string UntranslatedSuffix(string? languageCode) => NormalizeLanguage(languageCode) switch
    {
        "zh-TW" => "待譯",
        "en-US" => "Raw",
        "ja-JP" => "未翻訳",
        "ko-KR" => "미번역",
        "ru-RU" => "Без перевода",
        "es-ES" => "Sin traducir",
        _ => "待译"
    };

    static string TentativePrefix(string lang) => lang switch
    {
        "zh-TW" => "推測：",
        "en-US" => "",
        "ja-JP" => "推定：",
        "ko-KR" => "추정: ",
        "ru-RU" => "",
        "es-ES" => "",
        _ => "推测："
    };

    public static string ToTraditionalChinese(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        char[] chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (SimplifiedToTraditional.TryGetValue(chars[i], out char mapped))
                chars[i] = mapped;
        }
        return new string(chars);
    }

    public static string LocalizedTitle(EngineAttribute field, string? languageCode)
    {
        string lang = NormalizeLanguage(languageCode);
        string zh = TrainerCatalog.ChineseTitle(field);
        if (lang == "zh-CN") return zh;
        return LocalizeDisplayLabel(field, zh, lang);
    }

    public static string LocalizeDisplayLabel(EngineAttribute field, string zhLabel, string? languageCode)
    {
        string lang = NormalizeLanguage(languageCode);
        if (lang == "zh-CN") return zhLabel;

        string source = !string.IsNullOrWhiteSpace(field.SourceName) ? field.SourceName
            : !string.IsNullOrWhiteSpace(field.Label) && !zhLabel.EndsWith("待译", StringComparison.Ordinal) ? field.Label
            : field.Name;
        string cleanId = ExtractCleanIdentifier(source, field.Name);

        if (field.Meaning?.Basis != "adapter_contract" && !field.Name.StartsWith("tp:",StringComparison.Ordinal)
            && EngineFieldNames.StatFor(field.Name,EngineFieldNames.SemanticKey(field.Name))?.Label(lang) is { } specific)
            return specific;
        if (field.Meaning?.ConceptId is not { Length: > 0 } && zhLabel.StartsWith("推测：", StringComparison.Ordinal)
            && EngineFieldNames.ScalarContext(field)?.In(lang) is { } context)
            return TentativePrefix(lang) + context;
        string rawMember = EngineFieldNames.SemanticKey(field.Name);
        if (field.Meaning?.ConceptId is not { Length: >0 } && zhLabel.StartsWith("推测：",StringComparison.Ordinal)
            && GameplayVocabulary.Lookup(rawMember, lang, compose:false) == null
            && !ExactConceptTranslations.ContainsKey(EngineFieldNames.GameplayToken(rawMember))
            && TrainerCatalog.ComposeName(rawMember,lang) is { } inferred)
        {
            if (lang == "zh-TW" && RuntimePriorGuide.Default.TryResolveZhPlayerLabel(rawMember) is { } playerName)
                return TrainerCatalog.GuessPrefix(lang) + ToTraditionalChinese(playerName);
            return TrainerCatalog.GuessPrefix(lang) + inferred;
        }
        var localized = GameplayVocabulary.Lookup(cleanId, lang);
        if (lang == "zh-TW") return localized ?? ToTraditionalChinese(zhLabel);

        // 1. Exact known gaming concept match
        string compactKey = EngineFieldNames.GameplayToken(cleanId)
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal);
        if (ExactConceptTranslations.TryGetValue(compactKey, out var exact))
            return SelectLocale(exact, lang);
        if (localized != null) return localized;

        // 2. Tokenized CamelCase / snake_case phrase translation in target language
        var tokens = TokenizeIdentifier(cleanId);
        if (tokens.Count > 0)
        {
            var mapped = new List<string>(tokens.Count);
            int hitCount = 0;
            foreach (string tok in tokens)
            {
                if (tok is "cvar" or "code" or "rtti" or "item" or "ft" or "mono" or "il2cpp" or "var" or "is" or "has" or "be" or "by" or "for" or "from" or "of" or "to" or "in" or "the")
                    continue;
                if (WordGlossary.TryGetValue(tok, out var entry))
                {
                    mapped.Add(SelectWord(entry, lang));
                    hitCount++;
                }
                else if (lang == "en-US")
                {
                    mapped.Add(char.ToUpperInvariant(tok[0]) + (tok.Length > 1 ? tok[1..] : ""));
                }
                else
                {
                    mapped.Add(tok);
                }
            }

            if (mapped.Count > 0 && (lang == "en-US" || hitCount > 0))
            {
                string sep = lang is "ja-JP" ? "" : " ";
                string phrase = string.Join(sep, mapped);
                if (lang is "en-US" or "ru-RU" or "es-ES" && phrase.Length > 0)
                    phrase = char.ToUpperInvariant(phrase[0]) + phrase[1..];
                return TentativePrefix(lang) + phrase;
            }
        }

        // 3. Fallback cleanly with target language untranslated suffix
        if (zhLabel.EndsWith("· 待译", StringComparison.Ordinal))
            return zhLabel[..^4] + "· " + UntranslatedSuffix(lang);
        return cleanId.Length > 0 ? cleanId : zhLabel;
    }

    static string ExtractCleanIdentifier(string source, string fullName)
    {
        string raw = string.IsNullOrWhiteSpace(source) ? fullName : source;
        if (raw.StartsWith("cvar.", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("code.", StringComparison.OrdinalIgnoreCase))
            raw = raw[5..];
        int dot = raw.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < raw.Length && !raw[(dot + 1)..].StartsWith('+'))
            raw = raw[(dot + 1)..];
        return raw.Trim();
    }

    internal static List<string> TokenizeIdentifier(string name)
    {
        var tokens = new List<string>(8);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 96) return tokens;
        int start = -1;
        for (int i = 0; i <= name.Length; i++)
        {
            char c = i < name.Length ? name[i] : '\0';
            bool boundary = c == '\0' || !char.IsAsciiLetterOrDigit(c)
                || (start >= 0 && char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(name[i - 1])
                    || (i + 1 < name.Length && char.IsAsciiLetterUpper(name[i - 1]) && char.IsAsciiLetterLower(name[i + 1]))));
            if (boundary && start >= 0)
            {
                string part = name[start..i].ToLowerInvariant();
                if (part is not ("m" or "f" or "b" or "s" or "k" or "g" or "i" or "n" or "p"))
                    tokens.Add(part);
                start = char.IsAsciiLetterOrDigit(c) ? i : -1;
            }
            else if (start < 0 && char.IsAsciiLetterOrDigit(c))
            {
                start = i;
            }
        }
        return tokens;
    }

    static string SelectLocale((string ZhTw, string En, string Ja, string Ko, string Ru, string Es) t, string lang) => lang switch
    {
        "zh-TW" => t.ZhTw,
        "en-US" => t.En,
        "ja-JP" => t.Ja,
        "ko-KR" => t.Ko,
        "ru-RU" => t.Ru,
        "es-ES" => t.Es,
        _ => t.En
    };

    internal static string? GlossaryToken(string token, string? languageCode)
    {
        if (!WordGlossary.TryGetValue(token, out var entry)) return null;
        var lang = NormalizeLanguage(languageCode);
        if (lang is not ("zh-CN" or "zh-TW")) return SelectWord(entry, lang);
        string? value = TrainerCatalog.ChineseGlossaryToken(token);
        return value != null && lang == "zh-TW" ? ToTraditionalChinese(value) : value;
    }

    static string SelectWord((string En, string Ja, string Ko, string Ru, string Es) w, string lang) => lang switch
    {
        "en-US" => w.En,
        "ja-JP" => w.Ja,
        "ko-KR" => w.Ko,
        "ru-RU" => w.Ru,
        "es-ES" => w.Es,
        _ => w.En
    };
}
